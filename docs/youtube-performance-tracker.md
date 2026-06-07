# YouTube Performance Tracker

Started: 2026-06-05
Last updated: 2026-06-07

Objective:
- Reduce real YouTube watch-page latency from snapshot load to first decoded visible video frame.
- Keep changes generic browser/runtime fixes. No YouTube-specific shortcuts.
- Commit each verified source fix separately.
- Track failed experiments with enough detail that we do not repeat them.

## Measurement Protocol

Primary page:
- `https://www.youtube.com/watch?v=dQw4w9WgXcQ`

Useful command shape:
- `BROWSER_TRACE_BROWSE_TIMING=1`
- `JS_BASELINE_EXEC_TIMEOUT_MS=120000`
- `--browse https://www.youtube.com/watch?v=dQw4w9WgXcQ`

Timing fields to compare:
- `applyInlineScripts.newWorld`
- `scriptTotal`
- `totalApply`
- `browse.performNavigate` / `navigate.done`
- `browse.wait`
- `browse.renderFrameInitial`

Correctness proof needed:
- A screenshot alone is not enough unless it is known to be decoded video, not poster/player UI.
- Prefer a trace that proves media bytes were appended and a decoder frame was produced.
- Current useful media trace flags:
  - `JS_TRACE_MEDIA=1`
  - `JS_BROWSER_TRACE_YT_APP_CREATE=1`

## 2026-06-07 Current Attribution Checkpoint

Status: profiling/attribution source fix only. No runtime latency optimization was retained in this checkpoint.

## 2026-06-07 CSS Supports Allocation Fix

Status: verified source fix. This improves the render/layout slice, not the dominant JS apply gate.

Change:
- Moved the known CSS `@supports` property set out of `evaluateSupportsCondition` in `engine/Cascade.fs`.
- Before the fix, each supports evaluation rebuilt a persistent `Set<string>`.

Prediction:
- `Browser.Cascade.evaluateSupportsCondition` allocation should drop sharply.
- Whole-page `SetTreeNode<string>` allocation should drop.
- `updateContent.layout` / `renderFrame.contentReady` should improve.
- `totalApply` should not move materially.

Validation:
- Build passed: `.tmp/current/build-cascade-knownsupports-static.*`.
- Comparable before trace: `updateContent.layout=2200ms`, `renderFrame.contentReady=2368ms`, `totalApply` around `21.5s`.
- After run 1 `.tmp/current/youtube-cascade-knownsupports-static.*`: `updateContent.layout=1859ms`, `contentReady=1975ms`, `totalApply=21473ms`, `renderFrameInitial=26793ms`.
- After run 2 `.tmp/current/youtube-cascade-knownsupports-static-warm2.*`: `updateContent.layout=1883ms`, `contentReady=1998ms`, `totalApply=21226ms`, `renderFrameInitial=25812ms`.

Allocation trace:
- Before `.tmp/current/youtube-layout-hashset-gcverbose-alloc-stacks.txt`: sampled bytes `5391705992`; `SetTreeNode<string>=755415544`; `Browser.Cascade.evaluateSupportsCondition=455697600`; `SetTreeNode<string>` under supports `383530936`.
- After `.tmp/current/youtube-cascade-knownsupports-static-gcverbose-alloc-stacks.txt`: sampled bytes `5017280224`; `SetTreeNode<string>=361544592`; `evaluateSupportsCondition` is no longer a top app allocation frame.

Read:
- This is a real and correctly predicted fix, but only a secondary one for first-frame latency.
- It removes roughly `370MB` sampled allocation and about `300-400ms` from the layout/content-ready slice.
- The remaining long pole is still JS apply, especially `script#36` execution and broad property runtime.

## 2026-06-07 No-Speculation Re-Anchor

Status: measurement-only response to the concern that the work was becoming speculative.

Fresh current run:
- Artifact: `.tmp/current/youtube-rigorous-current3.*`.
- Not a valid warm latency baseline. It hit `Snapshot stale: source files changed since save`, rebuilt runtime setup, and took `elapsed=116.37s`.
- Setup dominated: `applyInlineScripts.newWorld=37769ms`, `applyInlineScripts.installModernDomCore=91147ms`, `setup=91159ms`.
- Read: this explains the apparent 100s path as cold snapshot rebuild/iteration cost, not the target snapshot-load-to-first-frame path.

Valid immediate warm rerun:
- Artifact: `.tmp/current/youtube-rigorous-current4-warm.*`.
- `elapsed=27.98s`, `applyInlineScripts.done=21657ms`, `navigate.done=24889ms`, `browse.waitVideoFrame=24902ms`, `browse.renderFrameInitial=27501ms`.
- Page summary: `setup=1370ms`, `compile=2942ms`, `exec=14700ms`, `lazyCompile=1286ms`, `scriptTotal=17671ms`, `totalApply=21642ms`, `allocTotal=1771772912`.
- Top scripts: `script#36 total=11887ms exec=10785ms`; `script#25 total=2715ms`; `script#23 total=1647ms`.
- Video-frame wait after navigation was `9ms`; media decode/display remains behind JS startup latency.

Current solid attribution:
- Wall gate: JS apply dominates first frame, about `21.6s` of the `27.5s` first rendered frame path.
- Single-script gate: `script#36` remains the largest bucket, about `11.9s` total and `10.8s` exec.
- CPU gate: latest valid perf still points to broad property runtime as the largest resolved main-thread bucket, about one third of the main `App` thread.
- Direct property counters still match that read: `script#36 dynGet=317113/probes=344759`, `dynSet=136854/insert=125071/probes=325193`, `flags get=53351`, `entryAt=21186`, `objFlags shapeSteps=134193`, `setExisting scanSteps=121970`.
- Secondary bucket: compile/lazy/allocation/GC remains real (`compile+lazy ~= 4.2s`, `allocTotal ~= 1.77GB`), but existing allocation traces show broad parser/CSS/compiler/lazy structures rather than one obvious runtime object.

Current discipline:
- Do not chase the cold snapshot rebuild as page latency.
- Do not implement another narrow own-dyn/property IC tweak without a specific counter and wall prediction; prior IC fixes moved counters more than wall time.
- The next retained source edit must predict movement in `script#36 exec`, `totalApply`, and either a broad property-runtime counter group or compile/lazy/allocation/GC metrics.

Reason:
- The work was drifting toward speculative micro-fixes.
- This checkpoint makes the cost split defensible before choosing the next runtime or compiler change.

Profiler attribution fix:
- Added generated-code perf-map ranges for BaselineV4 helper words, BaselineV4 lazy stubs, activation stubs, and Compile.fs adapter/thunk code.
- Latest build passed with `dotnet build app/App.fsproj --no-restore`.
- Effect on generated-code attribution:
  - Before helper labels: `N_memfd_jit_unknown=8.54%`, `js-code=0.10%`.
  - After BaselineV4 helper/lazy labels: `N_memfd_jit_unknown=5.69%`, `js-code=2.35%`.
  - After Compile adapter/thunk labels: `N_memfd_jit_unknown=5.12%`, `js-code=2.12%`.
- Remaining gap-only unknowns are mostly adjacent to known helpers:
  - `B_obj_get_by_name -> B_computed_string_dynmap_get_ic`: `1.99%`.
  - `B_obj_set_prop -> B_obj_assign`: `1.25%`.
  - `B_regex_compile -> B_regex_find_all_pos`: `1.16%`.
  - Smaller gaps near `B_dynamic_import` and one page function/GC boundary.

Latest valid warm perf run:
- Artifact: `.tmp/current/youtube-compile-adapter-perfmap-warm-perf.*`.
- Perf map: `/tmp/perf-2534356.map`, `51110` symbols.
- Wall:
  - `elapsed=31.07s`
  - `applyInlineScripts.done=22754ms`
  - `loadContent.done=24322ms`
  - `navigate.done=26041ms`
  - `browse.waitVideoFrame=26051ms`
  - `browse.renderFrameInitial=28550ms`
- Page JS:
  - `setup=1661ms`
  - `compile=3417ms`
  - `exec=14768ms`
  - `lazyCompile=1523ms`
  - `scriptTotal=18212ms`
  - `totalApply=22731ms`
  - `allocTotal=1759213248`
- `script#36` remains the largest script; `script#36.run elapsed=12166ms`.
- Video wait after navigation was `6ms`; video decode/display is not the current startup long pole.

Latest CPU attribution:
- All-thread leaf buckets:
  - `native-coreclr=32.55%`
  - `property-runtime=19.92%`
  - `managed-app=15.88%`
  - `native/other=12.08%`
  - `compile-managed=9.39%`
  - `other-js-builtin=5.61%`
  - `js-code=2.12%`
  - `regex-runtime=1.26%`
- Main `App` thread:
  - `property-runtime=33.84%`
  - `managed-app=18.58%`
  - `native/other=14.21%`
  - `native-coreclr=11.04%`
  - `other-js-builtin=9.53%`
  - `compile-managed=5.64%`
  - `js-code=3.59%`
- Property mechanism leaf split:
  - `shape-proto-scan=4.14%`
  - `named-set-semantics=3.76%`
  - `dynmap-get-probe=2.69%`
  - `dynmap-set-insert=2.47%`
  - `dynmap-enumeration=1.42%`
  - `define-property=1.02%`
- Call/apply is mostly inclusive stack ownership, but it is pervasive:
  - `B_fn_apply` inclusive `317.66%`
  - `JS_b4_compileCallFromStackWord` inclusive `162.19%`
  - `JS_b4_compileCallNoThisFromStackWord` inclusive `122.84%`

Current solid leads:
- Wall lead: first-frame latency is dominated by JS apply, not media.
- Single-script lead: `script#36` remains the largest wall bucket.
- CPU lead: the strongest resolved main-thread bucket is broad JS property runtime.
- Property-runtime shape: cost is distributed across named writes, dyn-map get/set probes and inserts, shape/proto scans, dyn-map enumeration, and defineProperty.
- Secondary buckets: compile/lazy/JIT and allocation/GC remain seconds-scale, but need a stronger prediction before a source edit.

Not current leads:
- Do not optimize video decode/display first.
- Do not special-case `ytcfg` or any one nearest-JS generated frame.
- Do not treat the remaining `N_memfd_jit_unknown` as an optimization target; it is mostly an address labeling gap adjacent to property/regex helpers.

Next source edit gate:
- Before editing runtime/compiler code, name the predicted movement in `script#36 exec`, `totalApply`, and one direct bucket.
- Acceptable target buckets: `property-runtime`, `named-set`, `dynGet/dynSet probes`, `shape/proto`, `entryAt/enumeration`, `call/apply`, or compile/lazy/allocation.
- Best-supported high-leverage candidates are generic call/apply lowering around BaselineV4 call words, or a property-runtime fix that attacks named-write/dyn-map/proto work with direct counter/timer evidence.

## 2026-06-07 Call/Allocation Lead Check

Status: measurement-only. No source edits were made.

Corrected call-count run:
- Artifact: `.tmp/current/youtube-rigor-callcounts-url.*`.
- Timing: `applyInlineScripts.done=22956ms`, `navigate.done=25982ms`, `browse.waitVideoFrame=25991ms`, `browse.renderFrameInitial=28451ms`.
- Page summary: `compile=3062ms`, `exec=15188ms`, `lazyCompile=1730ms`, `scriptTotal=18274ms`, `totalApply=22949ms`, `allocCompile=1130166712`, `allocExec=660702424`, `allocTotal=1790869136`.
- `script#36`: `total=12476ms`, `exec=11268ms`, `lazyCompile=1218ms`, `allocTotal=790681608`.
- `script#36` top call buckets account for about `520810` calls; nonzero-argument top buckets account for about `476813`.
- Hottest callsites are generic abstraction paths: `String`, two `Map/WeakMap get` sites, iterator `.next`, `Number`, `Reflect.metadata`, decorator helpers, `Reflect.decorate`, and `Map/WeakMap set`.

Important read:
- Transient args-array allocation is not the large managed-allocation source. The minimum JS-heap bytes for those top nonzero call buckets is only about `8.3MB`.
- Call dispatch may still be meaningful CPU/control overhead, but it is not the explanation for the `~1.8GB` managed allocation.
- Compile/lazy/allocation/GC remain a separate solid bucket: the corrected run allocated `~1.13GB` during compile and `~661MB` during exec, with GC counts in both phases.

Managed EventPipe sample:
- Artifact: `.tmp/current/youtube-rigor-dotnettrace-now/trace.nettrace`.
- Attribution-only because tracing overhead is heavy: `applyInlineScripts.done=35424ms`.
- It confirms the same shape: actual JS/builtin work is mostly `UNMANAGED_CODE_TIME`, while managed lazy-compile profiles include `BaselineV4.emitExprBody`, `emitStmtBody`, `compileFunctionBodyIntoSlot`, and `withStackCacheSuppressed`.
- `Environment.GetEnvironmentVariableCore` appears inside hot lazy-compile profiles; this is a plausible small compile-side cleanup, not currently the main seconds-scale runtime lever.

Discarded diagnostic:
- `.tmp/current/youtube-rigor-callcounts-now.*` used `--browse youtube`, which is not a URL alias. It tried to load a local file and timed out waiting for video; ignore that run.

Current conclusion:
- Solid lead 1: JS application is still the wall gate; media frame wait after navigation is negligible.
- Solid lead 2: `script#36` runtime is broad generic property/call/bootstrap work, especially collection/decorator/iterator abstractions.
- Solid lead 3: compile/lazy/allocation/GC are real secondary buckets and should be measured with `compile`, `lazyCompile`, `allocCompile`, and GC counts.
- Not yet justified: redoing the direct-call fast path. A prior attempt stack-overflowed; retry only with correct JS-call-frame/root-frame design and predicted wall movement.

## 2026-06-07 Rigorous Latency Reset

Status: measurement-only reset after user concern that the work was getting speculative. No source edits were made.

Fresh low-overhead live YouTube run:
- Artifact: `.tmp/current/youtube-rigor-reset-warm.*`.
- `elapsed=26.83s`, `applyInlineScripts.done=21259ms`, `navigate.done=24101ms`, `browse.waitVideoFrame=24112ms`, `browse.renderFrameInitial=26433ms`.
- Page summary: `setup=1814ms`, `compile=2893ms`, `exec=13905ms`, `lazyCompile=1332ms`, `scriptTotal=16823ms`, `lifecycle=407ms`, `totalApply=21243ms`, `allocTotal=1637350160`.
- Top scripts:
  - `script#36 total=11497ms exec=10340ms compile=1156ms lazyCompile=967ms allocTotal=676329056`.
  - `script#25 total=2455ms exec=2453ms`.
  - `script#23 total=1574ms compile=1045ms exec=528ms`.
- Video-frame wait after navigation was `11ms`; `.tmp/current/youtube-rigor-reset-warm/browse-initial.png` shows decoded video painted.

Fresh perf attribution:
- Artifact: `.tmp/current/youtube-rigor-reset-perf.*`, perf map `/tmp/perf-2382269.map`.
- Comparable timing: `totalApply=22069ms`, `script#36 total=12048ms`, `renderFrameInitial=27505ms`.
- Bucket summary: `.tmp/current/youtube-rigor-reset-perf.mapped-dso.txt`.
- Leaf buckets: `native-coreclr=29.39%`, `property-runtime=21.73%`, `managed-app=18.05%`, `native/other=10.32%`, `compile-managed=9.30%`, `other-js-builtin=6.83%`, `js-code=1.60%`, `managed-runtime=1.53%`, `regex-runtime=1.25%`.
- Main `dotnet` thread: `property-runtime=34.03%`, `managed-app=19.40%`, `native/other=13.27%`, `native-coreclr=10.74%`, `other-js-builtin=10.69%`, `compile-managed=5.73%`.
- GC threads: `.NET Server GC=12.01%`, `.NET BGC=4.42%` of all samples.
- Compiler threads: `.NET TP Worker=13.93%`, `.NET Tiered Com=5.22%` of all samples.
- Property helper leaves are broad: `B_objDictInsert=2.62%`, `B_objGetShapeChain=1.74%`, `B_objDynMapGet=1.58%`, `B_obj_get_by_name=1.57%`, `B_objSetNamedObjectPropProtoSetter=1.38%`, `B_objDynMapEntryAt=1.35%`, `B_obj_set_prop=1.32%`.

Fresh direct counters:
- Artifact: `.tmp/current/youtube-rigor-reset-counters.*`.
- Comparable timing: `totalApply=21997ms`, `script#36 total=12100ms`, `exec=10936ms`.
- `script#36`: `get=131219`, `set=90369`, `computedSet=19579`, `flags=48095`, `icSlow=32339`.
- Dyn map: `dynGet calls=316006 withMap=253225 hits=90543 probes=343570`; `dynSet calls=136355 created=44605 update=11512 insert=124787 grow=2337 probes=324241`.
- Shape/flags/set-existing: `shapeOrigins named=4163 namedOverflow=5 propFlags=1791 defineFlags=3427`; `objFlags shapeSteps=134193 shapeMisses=21638`; `setExisting calls=95236 scanSteps=111875 preExisting=58221 crossDyn probes=41999 hits=10110`.
- IC cache pressure is not the obvious issue: `ownData insert=1221 evict=175`, `ownDyn insert=26 evict=0`.

Current solid leads:
- First-frame latency is dominated by JS application, not media decode.
- `script#36` is the largest single wall bucket.
- The largest resolved main-thread CPU bucket is broad property runtime, tied by direct counters to dyn-map probes/inserts, named get/set, shape/proto checks, defineProperty/property flags, and set-existing scans.
- Allocation/GC and compile/JIT remain real secondary buckets: page allocation is still about `1.6GB`, GC threads are about `16%` of samples in the fresh perf run, and compile/lazy wall is about `4.2s`.

Not solid leads:
- Do not chase `ytcfg`/`ft1034` as a direct script#36 fix. Inclusive perf stacks point there, but filtered direct call counters did not.
- Do not chase one perf leaf such as `B_has_own_property_lookup` without direct counters; script#36 direct counters still show `hasOwn calls=0`.
- Do not chase video decode/display first; frames are decoded and painted after navigation with an `~11ms` wait.

Next acceptable source fix:
- Must be a generic shared runtime/compiler path with expected movement in `script#36 exec`, `totalApply`, and one direct counter group or perf bucket.
- The strongest candidates are property-runtime family work or allocation/GC reduction. A small helper fast path is not acceptable unless direct attribution predicts page-level movement.

### Rigor Follow-Up

Status: no source edits. This is the working interpretation of the fresh attribution.

Solid leads:
- The long pole is still JS page application, not media. In the fresh warm run, `applyInlineScripts.done=21259ms`; after navigation, `browse.waitVideoFrame` took only `11ms`.
- The biggest single wall bucket is `script#36`: `total=11497-12100ms`, `exec=10340-10936ms`, with about `676MB` allocation in the direct-counter run.
- The largest resolved main-thread CPU bucket is generic property runtime: `34.03%` of the main `dotnet` thread in `.tmp/current/youtube-rigor-reset-perf.mapped-dso.txt`.
- The property-runtime lead is backed by direct `script#36` counters, not just inclusive perf stacks:
  - `dynGet calls=316006`, `probes=343570`.
  - `dynSet calls=136355`, `insert=124787`, `probes=324241`.
  - `flags get=53150`, mostly `setFront=33625`, `protoSetter=10381`, `objGetPropFlags=9144`.
  - `objFlags shapeSteps=134193`, `shapeMisses=21638`.
  - `setExisting calls=95236`, `scanSteps=111875`, `crossDyn probes=41999`.

Source mechanisms matching the counters:
- `objDynMapGetFlags` / `objDynMapSetFlags` first call `objDynMapGet`, so descriptor/flags checks pay a full dynamic-map hash lookup.
- `objDynMapEntryAt` scans buckets from the start to find the nth live entry; `obj_keys_enum`, `obj_keys_enum_proto`, `Object.values`, `Object.entries`, and `Object.assign` call it repeatedly.
- Named writes route new properties to `objDynMapSet` once an object already has live dynamic-map entries, explaining the remaining broad `objDictInsert`/`dynSet` cost without implying a new shape explosion.

Current discipline:
- Do not chase `ytcfg`, `ft1034`, or one helper leaf as a standalone target.
- Do not treat `B_has_own_property_lookup` as a lead without matching direct counters.
- Do not optimize video decode/display first.
- Before an optimization, split or otherwise directly attribute the property-runtime cost enough to predict movement in `script#36 exec`, `totalApply`, and a specific counter bucket.

### Current Re-Anchor

Status: measurement-only response to the concern that the work was becoming too speculative. No source edits were made.

Fresh site-marker/cost attribution:
- Artifact: `.tmp/current/youtube-rigor-site-20260607-continue.*`.
- This run is **not** a latency baseline. Tracing distorted setup heavily: `elapsed=149.98s`, `applyInlineScripts.installModernDomCore=119564ms`.
- Use it only for distribution. Page-script timing was still informative: `scriptTotal=21544ms`; `script#36 total=14362ms`, `exec=13297ms`, `lazyCompile=3168ms`.
- Top `script#36` active function/property-cost rows:
  - `ft=19104`: `samples=73`, `propOps=51761`, `dynProbes=111593`, `flagShapeSteps=24501`.
  - `ft=24999 D`: `samples=34`, `propOps=27154`, `dynProbes=56614`, `flagShapeSteps=16195`.
  - `ft=1417`: `samples=31`, `propOps=24031`, `dynProbes=50017`.
  - `ft=20382`: `samples=26`, `propOps=20363`, `dynProbes=44306`.
- Read: this repeats the prior owner set: generated wrapper/setup, Map get/set helper, Polymer/custom-element setup, iterator paths, and defineProperty/property registration.

Fresh low-overhead timing:
- Artifact: `.tmp/current/youtube-rigor-lowoverhead-20260607-continue.*`.
- `elapsed=35.06s`, `applyInlineScripts.done=28868ms`, `navigate.done=31931ms`, `browse.waitVideoFrame=31939ms`, `browse.renderFrameInitial=34659ms`.
- Summary: `setup=2218ms`, `compile=3388ms`, `exec=20061ms`, `lazyCompile=2203ms`, `scriptTotal=23470ms`, `totalApply=28857ms`.
- `script#36 total=15369ms`, `exec=14093ms`, `compile=1276ms`, `lazyCompile=1547ms`.
- Video-frame wait after navigation was about `8ms`; media decode/display is still not the startup latency gate.

Fresh native perf cross-check:
- Artifact: `.tmp/current/youtube-rigor-perf-20260607-continue.*`, perf map `/tmp/perf-2409091.map`.
- Cleaner timing point: `elapsed=29.08s`, `applyInlineScripts.done=22378ms`, `navigate.done=25508ms`, `browse.waitVideoFrame=25519ms`, `browse.renderFrameInitial=28026ms`.
- `script#36 total=11979ms`, `exec=10714ms`, `lazyCompile=1004ms`.
- Main `dotnet` thread: `property-runtime=33.25%`, `managed-app=17.98%`, `native/other=15.20%`, `native-coreclr=11.34%`, `other-js-builtin=9.88%`, `compile-managed=5.62%`, `js-code=3.08%`.
- All-thread secondary buckets: `.NET Server GC=15.89%`, `.NET BGC=2.76%`, `.NET TP Worker=13.78%`, `.NET Tiered Com=5.02%`.
- Property mechanism leaf split: `shape-proto-scan=4.38%`, `named-set-semantics=3.48%`, `dynmap-get-probe=3.16%`, `dynmap-set-insert=2.85%`, `dynmap-enumeration=1.42%`, `define-property=1.03%`.

Current read:
- Solid lead: YouTube latency is still dominated by JS apply, with `script#36` as the largest single script.
- Solid lead: the largest resolved main-thread CPU bucket is generic property runtime, corroborated by direct counters, intrusive site-cost attribution, and low-overhead perf.
- Not solid: `ytcfg.d/get/set` appears as a nearest-JS perf caller again, but filtered call-count checks did not support treating it as the direct cause. Do not special-case `ytcfg`.
- Next source edit must name the bucket expected to move before implementation: `script#36 exec`, `totalApply`, and one of `property-runtime`, `dynGet/dynSet probes`, `named-set/shape-proto`, `entryAt/enumeration`, or allocation/GC.

### Current Profiling Check

Status: profiling-only response to the concern that latency work was becoming speculative. No source edits were made.

Fresh low-overhead counter run:
- Artifact: `.tmp/current/youtube-rigor-now-hotcounters.*`.
- Summary: `.tmp/current/youtube-rigor-now-hotcounters.summary.txt`.
- `elapsed=28.52s`, `applyInlineScripts.done=22167ms`, `navigate.done=25042ms`, `browse.waitVideoFrame=25054ms`, `browse.renderFrameInitial=27484ms`.
- Video-frame wait after navigation was only about `11ms`; media decode/display is not the current latency gate.
- Initial render/layout/write after video readiness was about `2.43s`.
- Page JS summary: `setup=1298ms`, `compile=3333ms`, `exec=14668ms`, `lazyCompile=1260ms`, `scriptTotal=18024ms`, `totalApply=22152ms`, `allocTotal=1737214048`.
- `script#36`: `total=12326ms`, `exec=11044ms`, `compile=1282ms`, `lazyCompile=892ms`, `allocTotal=676498200`.
- `script#36` direct counters: `get=131216`, `set=90379`, `computedSet=19577`, `flags=48095`, `icSlow=32368`.
- `script#36` property counters: `dynGet calls=316078 probes=343590`, `dynSet calls=136369 insert=124801 probes=324180`, `flags get=53152`, `objFlags shapeSteps=134193`, `setExisting calls=95250 scanSteps=111875`, `entryAt=21172`.

Fresh native perf cross-check:
- Artifact: `.tmp/current/youtube-rigor-now-perf.*`.
- Perf map: `/tmp/perf-2412653.map`.
- Summaries: `.tmp/current/youtube-rigor-now-perf.bucket.txt`, `.tmp/current/youtube-rigor-now-perf.property-mechanisms.txt`.
- Comparable timing: `totalApply=21869ms`, `script#36 total=11841ms`, `script#36 exec=10556ms`, `renderFrameInitial=26811ms`.
- All-thread leaf buckets: `native-coreclr=27.28%`, `property-runtime=22.53%`, `managed-app=17.53%`, `native/other=11.87%`, `compile-managed=10.10%`, `other-js-builtin=6.69%`, `js-code=1.52%`, `regex-runtime=1.42%`.
- Main `App` thread: `property-runtime=34.95%`, `managed-app=19.01%`, `native/other=14.23%`, `other-js-builtin=10.39%`, `native-coreclr=9.87%`, `compile-managed=5.72%`.
- Secondary all-thread buckets remain material: `.NET TP Worker=14.97%`, `.NET Server GC=9.55%`, `.NET Tiered Com=5.34%`, `.NET BGC=3.75%`.
- Property mechanism leaf split: `shape-proto-scan=5.06%`, `named-set-semantics=4.18%`, `dynmap-get-probe=2.89%`, `dynmap-set-insert=2.60%`, `dynmap-enumeration=1.60%`, `define-property=1.26%`, `dynmap-flags-descriptor=0.51%`.

Current read:
- Solid: the wall gate is JS application, especially `script#36`; video decode/display is not the blocker.
- Solid: generic property runtime is the largest resolved main-thread CPU bucket, corroborated by direct counters and native perf.
- Solid secondary leads: compile/lazy/JIT and allocation/GC are seconds-scale, but need stronger attribution before a source edit.
- Not solid: chasing `ytcfg` or one nearest-JS helper name.
- Next edit gate: name expected movement in `script#36 exec`, `totalApply`, and one direct bucket before implementation. The best-supported next diagnostic is a tighter split inside property runtime, especially named-set/shape-proto versus dyn-map get/set/enumeration.

## 2026-06-07 Post-HashSet Rigorous Checkpoint

Status: one retained source fix plus fresh attribution.

Committed fix:
- `b6cb409 Reduce BaselineV4 layout set allocation`.
- BaselineV4 layout analysis now keeps transient name sets as `HashSet<string>` instead of converting to F# `Set<string>` trees.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed before commit.
- `.tmp/current/layout-hashset-smoke.*` returned `72|100`.
- `.tmp/current/function-call-layout-hashset.*` returned `3|42|7|true|T:1:2:3:4|ok:true|true`.

Measured allocation effect:
- Before: `.tmp/current/youtube-rigor-restored-gcverbose2.*`.
  - Page sampled allocation `5606536800`, page metric `allocTotal=1885607360`.
  - Script#36 exec-heavy sampled allocation `984394584`.
  - Script#36 `allocCompile=480375032`.
- After: `.tmp/current/youtube-layout-hashset-gcverbose.*`.
  - Page sampled allocation `5391705992`, page metric `allocTotal=1657016568`.
  - Script#36 exec-heavy sampled allocation `861296360`.
  - Script#36 `allocCompile=368436352`.
- Read: the fix is real and generic, but mostly allocation/GC pressure. It does not explain the remaining long wall latency by itself.

Fresh low-overhead timing:
- Artifact: `.tmp/current/youtube-current-posthashset-warm.*`.
- Current worktree still has env-gated diagnostics, so this is a current-worktree measurement, not a clean-HEAD benchmark.
- `elapsed=27.20s`, `applyInlineScripts.done=21317ms`, `navigate.done=24338ms`, `browse.waitVideoFrame=24348ms`, `browse.renderFrameInitial=26833ms`.
- Summary: `setup=1553ms`, `compile=2925ms`, `exec=14116ms`, `lazyCompile=1233ms`, `scriptTotal=17065ms`, `totalApply=21301ms`, `allocTotal=1639421792`.
- `script#23`: `compile=1182ms`, `exec=456ms`, `total=1638ms`.
- `script#25`: `exec=2638ms`, `lazyCompile=326ms`, `total=2640ms`.
- `script#36`: `compile=1063ms`, `exec=10415ms`, `lazyCompile=860ms`, `total=11478ms`.
- Video frame wait after navigation was `6ms`; media decode/display is not the startup gate. Initial render/layout after the frame is still about `2.48s`.

Fresh post-fix perf:
- Artifact: `.tmp/current/youtube-current-posthashset-perf.*`.
- Perf map: `/tmp/perf-2377154.map`.
- Comparable timing: `elapsed=28.08s`, `totalApply=21595ms`, `script#36 exec=10643ms`, `browse.renderFrameInitial=26583ms`.
- DSO-aware summary: `.tmp/current/youtube-current-posthashset-perf.mapped-dso.txt`.
- Leaf buckets:
  - `native-coreclr=26.95%`
  - `property-runtime=22.28%`
  - `managed-app=16.83%`
  - `native/other=11.82%`
  - `compile-managed=10.39%`
  - `other-js-builtin=6.70%`
  - `js-code=2.42%`
  - `regex-runtime=1.40%`
- Thread split:
  - Main `dotnet` thread: `property-runtime=33.83%` of main-thread samples.
  - `.NET TP Worker=14.72%` of all samples; `compile-managed=43.78%` of that worker.
  - `.NET Tiered Com=5.30%`.
  - `.NET Server GC=9.99%`, `.NET BGC=3.57%`.
- Top property/helper leaves are broad: `B_objDictInsert`, `B_objDynMapGet`, `B_objDynMapEntryAt`, `B_obj_get_by_name`, `B_objGetShapeChain`, `B_obj_set_prop`, and `B_objSetNamedObjectPropProtoSetter`.

Hot function identity check:
- Helper aggregation pointed at `JS_b4_ft1034` and `JS_b4_ft1036`, but old notes warned generated-frame caller attribution can drift.
- Targeted body dump for identification only: `.tmp/current/youtube-current-posthashset-ftdump.*`, bodies in `.tmp/current/yt-ft-posthashset/`.
- Current identities:
  - `ft1034`: `ytcfg.d`.
  - `ft1035`: `ytcfg.get(k,o)`.
  - `ft1036`: `ytcfg.set(...)`.
  - `ft1042`: `handlePolymerError`.
  - `ft19021`: larger Object.defineProperty/polyfill-style body.
- Read: the current hot region is tiny helper calls plus broad property/dyn-map work around config/property registration. This is a generic runtime/compiler problem; do not special-case `ytcfg`.

Current solid leads:
- Lead A: JS apply is still the wall gate, about `21.3-21.6s` of a `26.6-26.8s` first rendered frame.
- Lead B: `script#36` execution is the largest single wall bucket: `~10.4-10.6s` exec plus `~0.9-1.0s` lazy compile.
- Lead C: property runtime is the largest resolved main-thread CPU bucket, about one-third of main-thread samples, spread across dyn-map/name/shape/define-property work.
- Lead D: compile/lazy/JIT and allocation/GC remain seconds-scale secondary buckets.
- Lead E: render/layout after decoded video is about `2.5s`, but not the first target while JS apply dominates.

Next non-speculative step:
- Do not implement another property fast path from a single perf leaf.
- Measure one falsifiable split first: hot tiny-helper call/arguments/no-inline cost versus generic computed/named dynamic-map property cost.
- A retained fix should move `script#36 exec`, `property-runtime` main-thread share, and a direct counter/timer bucket together.

## 2026-06-07 Restored-Tree Attribution Checkpoint

Status: measurement only; no source fix retained from this checkpoint.

Reason:
- The latency work was drifting toward speculative fixes.
- A direct BaselineV4 closure-call fast path was attempted from the call-count lead, but the focused call smoke stack-overflowed. That edit was reverted and not committed.

Restored-source validation:
- Build passed after the revert.
- Focused call smoke `.tmp/current/function-call-baseline-restored.*` returned `3|42|7|true|T:1:2:3:4|ok:true|true`.

Fresh warm timing:
- First restored run `.tmp/current/youtube-rigor-restored-warm1.*` was cache setup (`installModernDomCore=54690ms`) and is not latency data.
- Valid warm run: `.tmp/current/youtube-rigor-restored-warm2.*`.
- `elapsed=26.66s`, `applyInlineScripts.done=21254ms`, `navigate.done=23821ms`, `browse.waitVideoFrame=23832ms`, `browse.renderFrameInitial=26220ms`.
- Page summary: `setup=1516ms`, `compile=3084ms`, `exec=14082ms`, `lazyCompile=1608ms`, `scriptTotal=17187ms`, `totalApply=21237ms`, `allocTotal=1853850208`.
- `script#36`: `total=11616ms`, `compile=1276ms`, `exec=10339ms`, `lazyCompile=1025ms`.
- Video-frame wait after navigation was `11ms`; media decode/display is still not the startup long pole.

Fresh perf:
- Artifact: `.tmp/current/youtube-rigor-restored-perf.*`.
- Perf map: `/tmp/perf-2337711.map`.
- Comparable timing: `elapsed=29.09s`, `applyInlineScripts.done=22083ms`, `script#36 total=12024ms`, `exec=10690ms`, `browse.renderFrameInitial=27565ms`.
- Mapped summary: `.tmp/current/youtube-rigor-restored-perf.mapped-dso.txt`.
- Leaf buckets:
  - `native-coreclr=26.53%`
  - `property-runtime=22.95%`
  - `managed-app=18.16%`
  - `native/other=11.22%`
  - `compile-managed=10.48%`
  - `other-js-builtin=6.44%`
- First-mapped buckets:
  - `native-coreclr=27.80%`
  - `property-runtime=24.39%`
  - `managed-app=20.75%`
  - `compile-managed=12.43%`
  - `other-js-builtin=10.02%`
- Thread split:
  - Main `dotnet` thread: `property-runtime=34.97%` of main-thread samples.
  - `.NET Server GC + .NET BGC = 13.02%` of all sampled cycles.
  - `.NET TP Worker compile-managed = 6.64%` of all samples / `43.13%` of that worker.
  - `.NET Tiered Com = 5.36%` of all sampled cycles.

Call-dispatch read:
- Call-count artifact `.tmp/current/youtube-callcounts-current.*` shows `script#36` has hundreds of thousands of ordinary calls:
  - `plain/1=160052`
  - `method/1=119274`
  - `method/2=87145`
  - `plain/3=49180`
- Top sites include `String`, `Map.get`, iterator `.next`, `Number`, `Reflect.metadata`, `Reflect.decorate`, and `q.apply`.
- Perf still shows `B_fn_apply` mostly as inclusive stack ownership: first-mapped `B_fn_apply=3.97%`, inclusive `65.52%`.
- Read: call lowering is plausible because of frequency, but not a proven seconds-scale lever until a narrow timer/counter isolates args-array materialization plus `fn_apply`, or a correct minimal fast path is proven.

Current solid leads:
- JS apply remains the wall gate; `script#36` is the largest single script.
- Property runtime remains the largest resolved main-thread CPU bucket, but previous own-dyn IC fixes moved counters much more than wall time, so another property micro-fix needs a specific expected counter movement before editing.
- Compile/lazy/JIT is seconds-scale by wall time and visible on TP/tiered compiler threads.
- Allocation/GC is still material: `~13%` sampled cycles and `~1.85GB` page allocation in the valid warm run.

Next non-speculative work:
- Do not optimize from a single helper name.
- Either add low-overhead timing around call args-array creation/`fn_apply`, collect allocation/GC attribution for the remaining page allocation, or split compile/lazy timing enough to name a source fix.

## 2026-06-07 Write-IC Failed-Populate Skip

Status: retained source fix, committed as `5eae9a1`.

Measured lead:
- Valid warm baseline immediately before fix: `.tmp/current/youtube-rigorous-a760e3e-warm2.*`.
- `elapsed=28.94s`, `applyInlineScripts.done=23242ms`, `script#36 exec=11900ms`, `browse.waitVideoFrame=26115ms`, `browse.renderFrameInitial=28508ms`.
- Fresh perf: `.tmp/current/youtube-rigorous-a760e3e-perf.*`, map `/tmp/perf-2259618.map`.
- `B_has_own_property_lookup` was `7.70%` leaf, mostly `B_has_own_property_lookup <- B_ic_populate_own_data`; this was a write-populate failure path, not direct user `hasOwnProperty`.

Fix:
- Successful write-IC populate still installs a fast path.
- Failed populate attempts now mark the write IC state as attempted/uncacheable and poison entry0 through typed IC payload fields.
- The generated named-write slow path checks IC `State`, not just `EntryCount`, before calling `ic_populate_own_data` again.

Verification:
- Build: `.tmp/current/build-writeic-negative-populate-final.*`.
- Smoke: `.tmp/current/write-ic-negative-populate-final-smoke.*`, including repeated prototype setter writes.
- Final warm YouTube: `.tmp/current/youtube-writeic-negative-populate-final-refresh.*` loaded the snapshot, so it is valid warm data.
- Result: `elapsed=26.44s`, `applyInlineScripts.done=21620ms`, `script#36 exec=10553ms`, `scriptTotal=17318ms`, `browse.waitVideoFrame=23619ms`, `browse.renderFrameInitial=26028ms`.
- Video frame wait hit in `8ms`.
- Post-fix perf: `.tmp/current/youtube-writeic-negative-populate-perf.*`, map `/tmp/perf-2278942.map`; `B_has_own_property_lookup` fell to `1.46%` leaf and the old `B_ic_populate_own_data` immediate-caller stack disappeared from the top list.

Read:
- This was a solid high-leverage property-runtime fix: about `1.6-1.9s` off JS apply and about `2.4-2.5s` off first decoded frame versus the immediate pre-fix warm sample.
- Remaining measured buckets are generic property runtime (`~35%` leaf in post-fix perf), compile/JIT, regex, and layout/render after navigation.

## 2026-06-07 Write-IC Populate-Once Fix

Status: retained source fix.

Measured lead:
- Fresh perf on current build: `.tmp/current/youtube-rigorous-current-perf2.*`, map `/tmp/perf-2201572.map`.
- Before fix: `applyInlineScripts.done=24244ms`, `script#36 total=13851ms`, `exec=12455ms`, `browse.renderFrameInitial=29571ms`.
- Perf repeatedly pointed at named-write/property runtime around `ic_populate_own_data`; direct counters showed the raw `hasOwn` perf label was not a reliable semantic target.

Fix:
- Named write IC slots now start empty.
- `ic_populate_own_data` marks the slot initialized on successful cache population.
- Named-write slow path populates only empty write ICs, avoiding repeated full cache-population scans and monomorphic cache churn at polymorphic write sites.

Verification:
- Build: `.tmp/current/build-writeic-populate-once.*`.
- Smoke: `.tmp/current/write-ic-populate-once-smoke.*`.
- Warm YouTube after snapshot refresh: `.tmp/current/youtube-writeic-populate-once-warm.*`.
- Result: `elapsed=28.86s`, `applyInlineScripts.done=23146ms`, `script#36 total=13302ms`, `exec=11978ms`, `scriptTotal=19000ms`, `browse.waitVideoFrame=25974ms`, `browse.renderFrameInitial=28430ms`.
- Video frame wait hit in `4ms`, so playback still reaches decoded frame display.

Read:
- Warm improvement is real but modest: roughly `1.1s` off JS apply and `0.5-0.7s` off the largest script in this run.
- Remaining high-leverage buckets are still `script#36` property/runtime, compile/lazy/JIT, and allocation/GC.

## 2026-06-07 Post-Debug-Gate Rigorous Attribution Refresh

Status: measurement only; no source fix.

Purpose:
- Re-anchor the latency investigation after the committed debug-format allocation fix.
- Avoid selecting the next source target from a single perf leaf or a stale counter.

Valid warm baseline:
- Artifact: `.tmp/current/youtube-rigorous-post-debug-warm2.*`
- `elapsed=28.52s`, `applyInlineScripts.done=23525ms`, `navigate.done=25645ms`, `browse.waitVideoFrame=25656ms`, `browse.renderFrameInitial=28101ms`.
- Summary: `setup=1583ms`, `compile=3278ms`, `exec=15945ms`, `lazyCompile=1397ms`, `scriptTotal=19250ms`, `totalApply=23509ms`, `allocTotal=1827227952`.
- Top scripts:
  - `script#36`: `total=13380ms`, `compile=1315ms`, `exec=12064ms`, `lazyCompile=1023ms`, `allocExec=309216400`.
  - `script#25`: `total=2583ms`, `exec=2581ms`, `lazyCompile=326ms`.
  - `script#23`: `total=1843ms`, `compile=1278ms`, `exec=565ms`.
- Read: video wait after navigation was `11ms`; the current gate remains JS startup/apply, not media decode.

Direct counter run:
- Artifact: `.tmp/current/youtube-rigorous-post-debug-counters.*`
- `script#36`: `get=131217`, `set=83702`, `computedSet=19577`, `flags=48095`, `icSlow=32330`.
- Dyn-map work: `dynGet calls=310617 probes=331743`, `dynSet calls=130974 probes=312399`, `stringEq=84901`.
- Shape/flags/write work: `objFlags shapeSteps=134193`, `shapeMisses=21638`, `setExisting calls=88569`, `scanSteps=84331`, `crossDyn probes=36620`.
- IC cache pressure: `ownData insert=1220 evict=175`, `ownDyn insert=26 evict=0`.

CPU perf sample:
- Artifact: `.tmp/current/youtube-rigorous-post-debug-perf.*`
- Perf map: `/tmp/perf-2194666.map`; summary: `.tmp/current/youtube-rigorous-post-debug-perf.mapped-dso.txt`.
- Comparable timing: `elapsed=31.08s`, `totalApply=24382ms`, `script#36 total=13849ms`, `renderFrameInitial=29382ms`.
- First-mapped buckets: `native-coreclr=31.32%`, `property-runtime=26.41%`, `managed-app=18.29%`, `compile-managed=10.45%`, `other-js-builtin=8.81%`.
- Main `dotnet` thread: `property-runtime=39.55%` of main-thread samples.
- GC threads: Server GC `14.83%`, BGC `3.03%`.

Perf/counter reconciliation:
- Artifact: `.tmp/current/youtube-rigorous-post-debug-perf-counters.*`
- Same-run counters still showed `script#36 hasOwn calls=0`, while perf still labeled `B_has_own_property_lookup` at `5.93%` leaf.
- Source inspection found `ic_populate_own_data` does not call `has_own_property_lookup`; their perf-map ranges are adjacent.
- Read: do not target `B_has_own_property_lookup` by name. The reliable lead is broader property runtime around IC population/prototype/dyn-map/shape work, plus the known counter blind spot for post-script/microtask/message/lifecycle execution.

Current solid leads:
- Wall gate: JS apply, `23.5-24.8s` of the `28-29s` first-frame path.
- Largest single wall bucket: `script#36`, about `13.4-14.2s`.
- Largest resolved main-thread CPU bucket: property runtime, about `37-40%` of main-thread samples, backed by direct named/dyn-map counters.
- Secondary real buckets: compile/lazy/JIT (`compile=3.1-3.5s`, `lazyCompile=1.4-1.5s`) and GC/allocation (`~18%` GC-thread samples in the non-counter perf run).
- Next non-speculative measurement: close the counter blind spot across post-script/microtask/processMessages/lifecycle work, or collect allocation/GC attribution for the remaining `~1.8GB` page allocation.

## 2026-06-07 Current Rigorous Latency Checkpoint

Status: measurement only; no source fix retained from this checkpoint.

Purpose:
- Reset from speculative experiments to concrete wall-time attribution after the lazy child-ref allocation fix.
- Recheck current warm latency, direct `script#36` counters, active source-site ownership, and native perf buckets.

Clean warm baseline:
- Artifact: `.tmp/current/youtube-rigorous-current-warm.*`
- `elapsed=30.20s`, `applyInlineScripts.done=25219ms`, `navigate.done=27353ms`, `browse.waitVideoFrame=27364ms`, `browse.renderFrameInitial=29781ms`.
- Summary: `setup=1658ms`, `compile=3988ms`, `exec=16865ms`, `lazyCompile=2275ms`, `scriptTotal=20875ms`, `totalApply=25203ms`.
- `script#36`: `compile=1296ms`, `exec=12950ms`, `total=14247ms`, `lazyCompile=1824ms`, `allocExec=719375192`.
- Read: media/decode is not the long pole here; video-frame wait after navigation was about `10ms`. The gate is still JS apply, especially `script#36`.

Direct counter run:
- Artifact: `.tmp/current/youtube-rigorous-current-builtin.*`
- `elapsed=31.27s`, `totalApply=25793ms`, `script#36 total=14751ms`, `exec=13487ms`, `lazyCompile=1855ms`.
- `script#36` ops: `get=131653`, `set=83839`, `computedSet=19578`, `flags=48095`, `icSlow=32466`.
- `script#36` dyn-map: `dynGet calls=311650`, `dynGet probes=332962`, `dynSet calls=131401`, `dynSet probes=313437`, `stringEq=85167`.
- `script#36` flags/shape: `flags get=53351`, `protoSetter=10381`, `setFront=33826`, `objGetPropFlags=9144`, `objFlags shapeSteps=134193`.
- `script#36` named-write duplication: `setExisting calls=88910`, `scanSteps=94426`, `preExisting=51691`, `crossDyn probes=36713`, `hits=4735`.
- `hasOwn calls=0`; `icPopulate calls=0` remains **not trustworthy**, because the `ic_populate_own_data` counter slots exist but that builtin currently does not increment them.

Active site-cost run:
- Artifact: `.tmp/current/youtube-rigorous-current-sitecost.*`
- Diagnostic overhead: `elapsed=33.75s`, `totalApply=28301ms`, `script#36 exec=14665ms`, `lazyCompile=3091ms`.
- `script#36` totals: `obj_get_by_name=131217`, `obj_set_prop=83702`, `obj_get_prop_flags=48095`, `ic_slow_get=32330`.
- Top active samples:
  - `ft=19102` wrapper body: `59 samples`, `20.3%`.
  - `ft=-1` top-level `Write(This.default_kevlar_base,true)`: `53 samples`, `18.2%`.
  - `ft=24997 D`: `16 samples`, `5.5%`.
  - `ft=20380` iterator helper: `16 samples`, `5.5%`.
  - `ft=1415` Polymer/custom-element wrapper: `15 samples`, `5.2%`.
- Top active property-cost functions:
  - `ft=19102`: `propOps=56167`, `dynProbes=140891`, `flagShapeSteps=19144`.
  - `ft=20380`: `propOps=23459`, `dynProbes=46713`, `flagShapeSteps=13787`.
  - `ft=24997`: `propOps=22986`, `dynProbes=50501`, `flagShapeSteps=12894`.
  - `ft=1415`: `propOps=21580`, `dynProbes=43466`, `flagShapeSteps=11227`.
- Read: ownership is broad but stable: wrapper/bootstrap, iterator helpers, Map/cache helpers, Polymer/custom-element paths, and `Object.defineProperty`/property registration. This argues for a shared runtime/compiler path, not a YouTube-specific shortcut.

Current native perf:
- Artifact: `.tmp/current/youtube-rigorous-current-perf.*`
- Warm validity: `elapsed=32.07s`, `totalApply=25640ms`, `script#36 total=14482ms`, `exec=13169ms`, `lazyCompile=1920ms`.
- DSO-aware buckets from `.tmp/current/youtube-rigorous-current-perf.mapped-dso.txt`:
  - leaf: `native/other=30.78%`, `native-coreclr=27.84%`, `property-runtime=23.68%`, `managed-app=8.08%`, `other-js-builtin=6.10%`, `js-code=2.02%`, `regex-runtime=1.42%`.
  - first mapped: `native-coreclr=29.60%`, `property-runtime=25.29%`, `managed-app=24.13%`, `other-js-builtin=9.97%`, `js-code=4.97%`.
  - main `dotnet` thread: `property-runtime=23.68%` of all samples / `35.34%` of main-thread samples.
  - GC threads: `.NET Server GC=10.55%`, `.NET BGC=3.50%`.
- Read: property runtime is still the largest resolved main-thread bucket and is backed by direct counters. GC remains meaningful but smaller than before the allocation fix. Native/CoreCLR/doublemapper remains partly unresolved and needs direct timers or better symbolization before it can drive a source edit.

Discarded instrumentation attempt:
- Tried to add direct counters inside `ic_populate_own_data` using the existing counter slots.
- Smoke did not exercise the path; full YouTube run `.tmp/current/youtube-icpopulate-counters.*` segfaulted after stale snapshot rebuild and at script execution start (`exit=139`).
- The patch was reverted; build passed in `.tmp/current/build-after-icpopulate-revert.*`.
- Snapshot/iteration loop was restored after the revert:
  - `.tmp/current/youtube-after-icpopulate-revert-refresh.*` was the expected stale-snapshot rebuild (`setup=89311ms`) and is not latency data.
  - `.tmp/current/youtube-after-icpopulate-revert-warm.*` returned to the warm range: `elapsed=30.45s`, `totalApply=25115ms`, `script#36 total=14189ms`, `exec=12920ms`, `lazyCompile=1897ms`, `browse.renderFrameInitial=30055ms`.
- Do not repeat that low-level instrumentation as-is. If the IC-populate/`has_own_property_lookup` perf lead matters, use a safer attribution route first.

Solid current leads:
- The wall gate is JS apply, not media: `~25-26s` to finish scripts, first video frame available almost immediately after navigation.
- `script#36` is still the largest script: `~14.2-14.8s`.
- Within `script#36`, property runtime remains the strongest resolved CPU/counter bucket: `~35%` of main-thread samples plus hundreds of thousands of named/dyn-map operations.
- Lazy compile is real but smaller: `~1.8-1.9s` in the low-overhead runs.
- GC is still measurable: about `14%` of perf samples across server/background GC threads in the current perf run.

Next measured path:
- Do not chase another narrow helper from a perf leaf alone.
- Pick one of these measurable buckets before editing:
  - shared property runtime: reduce `script#36 exec`, direct named/dyn-map counters, and perf `property-runtime`;
  - allocation/GC: collect a post-child-ref EventPipe allocation/GC attribution and reduce a named allocation source;
  - unresolved native/CoreCLR: add direct timers around the suspected managed/JIT/native transition rather than interpreting `doublemapper` symbols.

## 2026-06-07 Verified Fix: Gate BaselineV4 Function Debug Formatting

Status: retained and committed.

Measured cause:
- Post-child-ref EventPipe allocation showed the previous child-ref sequence allocation was gone.
- Remaining `script#36` window allocation was dominated by compiler/lazy-compile machinery: `System.Byte[]`, F# `SetTreeNode<string>` / lists / sets, `Int32[]`, and reflection-heavy types such as `CustomAttributeRecord[]`, `RuntimeMethodInfoStub`, `CompilationMappingAttribute`, and `UnionCaseInfo`.
- `compileBaselineV4` always installed `recordBaselineV4FuncTableDebugInfo` as `OnFunctionCompiled`, even in normal non-tracing runs. That formatted function debug strings for every compiled/lazy-compiled function, including `%A` formatting of F# union values.

Change:
- `OnFunctionCompiled` now records formatted function-table debug info only when a relevant tracing/debug env is enabled:
  - `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_EXEC=1`
  - `JS_BASELINE_V4_TRACE_FUNC_MAP=1`
  - `JS_BASELINE_V4_TRACE_FUNC_BODY=1`
  - `JS_BASELINE_V4_TRACE_FUNC_BODY_IDS`
  - `JS_BASELINE_V4_TRACE_FUNC_BODY_DUMP_DIR`

Validation:
- Build: `.tmp/current/build-gate-b4-ft-debug.*`
- Smoke: `.tmp/current/gate-b4-ft-debug-smoke.*`, result `52`.
- Snapshot refresh: `.tmp/current/youtube-gate-b4-ft-debug-refresh.*` was expectedly cold and not used for latency.

Warm before:
- `.tmp/current/youtube-after-icpopulate-revert-warm.*`
- `elapsed=30.45s`, `totalApply=25115ms`, `browse.renderFrameInitial=30055ms`.
- Summary: `compile=3898ms`, `exec=16798ms`, `lazyCompile=2342ms`, `allocCompile=1568242184`, `allocExec=940041112`, `allocTotal=2508283296`.
- `script#36`: `total=14189ms`, `exec=12920ms`, `lazyCompile=1897ms`, `allocExec=719540904`.

Warm after:
- `.tmp/current/youtube-gate-b4-ft-debug-warm.*`
  - `elapsed=28.77s`, `totalApply=23630ms`, `browse.renderFrameInitial=28364ms`.
  - Summary: `compile=3294ms`, `exec=15756ms`, `lazyCompile=1249ms`, `allocCompile=1327949928`, `allocExec=504056656`, `allocTotal=1832006584`.
  - `script#36`: `total=13196ms`, `exec=11915ms`, `lazyCompile=868ms`, `allocExec=309291040`.
- `.tmp/current/youtube-gate-b4-ft-debug-warm2.*`
  - `elapsed=28.51s`, `totalApply=23530ms`, `browse.renderFrameInitial=28094ms`.
  - Summary: `compile=3209ms`, `exec=16061ms`, `lazyCompile=1454ms`, `allocCompile=1321446776`, `allocExec=504656200`, `allocTotal=1826102976`.
  - `script#36`: `total=13478ms`, `exec=12173ms`, `lazyCompile=1053ms`, `allocExec=309248392`.

Read:
- This is a real generic latency/allocation fix.
- It reduces first-frame path by roughly `1.7-2.0s` versus the adjacent warm baseline.
- It cuts `script#36` exec allocation by about `410MB` and page exec allocation by about `435MB`.
- It also reduces measured lazy-compile wall time by avoiding always-on debug metadata formatting during lazy body compilation.

## 2026-06-07 Verified Fix: Cold Own Dyn-Map Read Probe

Status: retained and verified; small win, not the main lever.

### Change

- Added `ic_try_get_own_dynmap` before full `ic_slow_get` on ordinary named-read IC misses when the receiver already has an own dynamic map.
- It only handles own dynamic-map data properties. Missing, inherited, accessor, proxy, `__proto__`, and non-object cases still fall through to the existing full semantic slow path.
- The helper uses typed pointer access for the last dyn-map pair index read: `ptr<int64> ... |> deref`.
- Smoke testing found a call-frame bug: root-frame pop clobbered `RDI`, so helper misses reached `ic_slow_get` with the wrong receiver. The probe now saves/restores receiver, IC slot, and symbol in a 32-byte save area.

### Validation

- Build:
  - `.tmp/current/build-ic-own-dyn-probe-save-rdi.*`
- Focused smoke:
  - `.tmp/current/ic-own-dyn-probe-smoke-save-rdi.*`
  - Covers own dyn-map read, inherited getter fallback, and mixed shape/dyn reads.
- Runtime suite:
  - `.tmp/current/app-test-ic-own-dyn-probe-save-rdi.*`
  - `383/383 passed`, elapsed `2:41.10`.

### YouTube Before/After

Baseline:
- `.tmp/current/youtube-rigorous-builtin-perf.*`

After:
- `.tmp/current/youtube-ic-own-dyn-probe-warm.*`
- First post-source-change run `.tmp/current/youtube-ic-own-dyn-probe.*` rebuilt runtime setup (`setup=63331ms`) and is not useful for end-to-end comparison.

Comparable result:
- `totalApply`: `26677ms -> 26140ms`.
- `script#36 exec`: `13974ms -> 13711ms`.
- `script#36 icSlow`: `86835 -> 68050`.
- `script#36 lookup ownDyn`: `54558 -> 35776`.
- `script#36 dynGet probes`: `475713 -> 486692`.
- `script#36 dynMap stringEq`: `127571 -> 130732`.
- Warm first-frame path stayed in the same broad range: `navigate.done=28381ms`, `browse.waitVideoFrame=28391ms`, `browse.renderFrameInitial=30733ms`.

Read:
- The fix is real because it reduces the measured `script#36` IC slow path and moves comparable `totalApply` by about `0.5s`.
- It also proves this path is not the dominant remaining gap: large dyn-map probing/string equality work remains, and YouTube latency is still mostly `script#36` framework/bootstrap execution.
- Next work should return to attribution for the remaining seconds-scale bucket rather than adding more narrow IC probes.

## 2026-06-07 Current Latency Attribution

Status: one small source fix retained; remaining lead still needs deeper attribution before another source edit.

### Perf-Leaf Correction: `has_own_property_lookup` Discarded

Status: measurement only; no source fix.

Why:
- The post-proto-setter perf-map run ranked `B_has_own_property_lookup` as the largest helper leaf, but source search did not show a plausible active call path.
- Added temporary direct counters before using that symbol as a fix target.

Artifacts:
- Invalid:
  - `.tmp/current/youtube-property-attrib.*`: low-level counter used `load64i`, causing JS bridge setup failure.
  - `.tmp/current/youtube-property-attrib2.*`: low-level IC-populate counter increments segfaulted during cold setup/script start.
  - `.tmp/current/property-attrib-smoke.*`: tiny property smoke also segfaulted with those low-level increments.
- Valid:
  - `.tmp/current/property-attrib-smoke3.*`: tiny property smoke passed after removing low-level IC-populate increments.
  - `.tmp/current/youtube-property-attrib3.*`: counter attribution only; wall time polluted by snapshot rebuild.
  - `.tmp/current/youtube-rigorous-warm-after-attrib.*`: clean warmed timing after attribution.

Direct counter result for `script#36`:
- `hasOwn calls=0`, `hasOwn shapeSteps=0`.
- `objFlags shapeSteps=134193`, `objFlags shapeMisses=21638`.
- Other direct counters: `flags=48095`, `icSlow=68051`, `dynGet calls=338904/probes=376456`, `dynSet calls=130979/probes=312726`, `dynMap stringEq=101324`.

Read:
- The mapped `B_has_own_property_lookup` perf leaf is not a reliable fix lead for the YouTube warm path.
- `obj_get_prop_flags` does real shape scanning, but the count is moderate relative to the remaining `script#36` wall time.
- The retained lead remains broad warm JS bootstrap property work: named writes/shape transitions, dyn-map get/set/probes, IC slow paths, plus the separate lazy compile bucket.

Clean warmed timing:
- `elapsed=30.47s`, `totalApply=25333ms`, `navigate.done=27676ms`, `browse.waitVideoFrame=27688ms`, `browse.renderFrameInitial=30077ms`.
- `script#36`: `compile=1304ms`, `exec=13192ms`, `total=14496ms`, `lazyCompile=1919ms`.
- Media is still not the long pole; video wait hit `8ms` after navigation.

Next attribution gate:
- Split `script#36` property work by source site or by runtime path using direct counters.
- Prioritize named write/new-property/dyn-set probes and dyn-get/IC slow paths.
- Do not use the old `B_has_own_property_lookup` leaf as justification for a source edit.

### Site-Cost Attribution For `script#36`

Status: diagnostic instrumentation only; no source fix.

Change:
- Added temporary sampled site-cost aggregation in the JIT runner.
- It attributes existing counter deltas to the active function/site:
  - `propOps = obj_get_by_name + obj_set_prop + obj_get_prop_flags + ic_slow_get`
  - `dynProbes = dynMapGetProbes + dynMapSetProbes`

Artifact:
- `.tmp/current/youtube-site-cost-attrib.*`
- Attribution-only: wall time was polluted by site markers and snapshot rebuild (`elapsed=133.64s`, `setup=97027ms`).

`script#36` totals:
- `jit-exec completed in 15092ms`.
- `get=131215`, `set=83702`, `flags=48095`, `icSlow=68050`.
- `dynGet probes=376428`, `dynSet probes=312703`, `dynMap stringEq=101306`.
- `hasOwn calls=0`.

Top active functions by sampled property/probe cost:
- `ft=19105` wrapper: `propOps=65140`, `dynProbes=151149`, `samples=120`.
- `ft=1417` Polymer/custom-element wrapper: `propOps=37679`, `dynProbes=69383`, `samples=45`.
- `ft=25000 D` Map cache helper: `propOps=25032`, `dynProbes=46358`, `samples=30`.
- `ft=20383` iterator wrapper: `propOps=19826`, `dynProbes=34591`, `samples=23`.
- `ft=22245` `Object.defineProperty`/decorator path: `propOps=14697`, `dynProbes=25189`, `samples=17`.
- `ft=45153` Polymer property registration: `propOps=13014`, `dynProbes=25380`, `samples=16`.

Top active positions by sampled property/probe cost:
- `ft=1417 site=11`: `Call(Read(Var(m).call),3)`, `propOps=18550`, `dynProbes=33470`.
- `ft=20383 site=4`: iterator/sequence branch, `propOps=17861`, `dynProbes=31673`.
- `ft=22245 site=15`: `Object.defineProperty`, `propOps=11221`, `dynProbes=18991`.
- `ft=25000 site=12`: construct cache/map object, `propOps=8493`, `dynProbes=14861`.
- `ft=25000 site=7`: `Map.get`, `propOps=8336`, `dynProbes=15291`.
- `ft=45152 site=14`: return path, `propOps=8190`, `dynProbes=15248`.

Read:
- The measured ownership split is broad but concrete: wrapper/bootstrap, Polymer/custom elements, Map cache helper, iterator helper, and defineProperty/property registration.
- `ft=-1` `Write(This.default_kevlar_base,true)` remains high by active-position samples, but the direct property/probe deltas are mostly inside `ft=19105` and the helper functions. Do not use active-position samples alone as the fix target.
- Next source fix should target a generic first-execution property path used across these sites: named write/new-property/dyn-map set/get/IC population, not a YouTube-specific or single-helper shortcut.

### Split-Cost Attribution Checkpoint

Status: measurement only; no source fix.

Why:
- The previous sampled site-cost rows identified owner functions but combined property reads, writes, descriptor/flag checks, IC slow path, and dyn-map probes into broad buckets.
- Added split buckets to the JIT sampler so each hot row now reports `get`, `set`, `flags`, `ic`, `dynGetProbes`, `dynSetProbes`, and prop-flags shape scan counters.

Fresh warm baseline before the split trace:
- Artifact: `.tmp/current/youtube-rigorous-warm-current.*`
- `elapsed=31.48s`, `applyInlineScripts.done=26157ms`, `navigate.done=28570ms`, `browse.waitVideoFrame=28581ms`, `browse.renderFrameInitial=31109ms`.
- Summary: `setup=1596ms`, `compile=3879ms`, `exec=17833ms`, `lazyCompile=2369ms`, `scriptTotal=21728ms`, `totalApply=26144ms`.
- `script#36`: `compile=1269ms`, `exec=13687ms`, `total=14957ms`, `lazyCompile=1917ms`.
- Video wait hit `9ms` after navigation; media/decode remains behind JS apply.

Split attribution artifact:
- `.tmp/current/youtube-cost-split-attrib.*`
- Attribution-only: snapshot stale after instrumentation (`setup=96976ms`, `elapsed=130.57s`), so use script-internal counters rather than total wall time.

`script#36` totals:
- `jit-exec completed in 16268ms`.
- `get=131243`, `set=83702`, `flags=48095`, `icSlow=68051`.
- `dynGet probes=376316`, `dynSet probes=312481`.
- `objFlags shapeSteps=134193`, `objFlags shapeMisses=21638`.
- `hasOwn calls=0`.

Top active functions by sampled property/probe cost:
- `ft=19104` wrapper: `propOps=84636` (`get=30102`, `set=27136`, `flags=11014`, `ic=16384`), `dynProbes=193254`, `samples=158` (`24.7%`).
- `ft=1417` Polymer/custom-element wrapper: `propOps=29667`, `dynProbes=57280`, `samples=42` (`6.6%`).
- `ft=24999 D` Map cache helper: `propOps=22841`, `dynProbes=42570`, `samples=32` (`5.0%`).
- `ft=20382` iterator wrapper: `propOps=14118`, `dynProbes=26542`, `samples=20` (`3.1%`).
- `ft=45182` `Object.defineProperty` path: `propOps=8626`, `dynProbes=17027`, `samples=12`.
- `ft=19959` helper read/assign path: `propOps=8273`, `dynProbes=13389`, `flagShapeSteps=6328`, `samples=12`.

Read:
- We now have solid leads, but they are not a single tiny helper. The long pole is still warm JS apply, especially `script#36` first execution.
- The property bucket is broad and concrete: wrapper/bootstrap, Polymer/custom element registration, Map cache helpers, iterator helpers, and defineProperty/decorator/property registration.
- The direct bucket is roughly `331k` named/flag/IC ops and `689k` dyn-map probes in `script#36`.
- `obj_get_prop_flags` shape scanning is measurable but not by itself enough to explain the full wall bucket; `hasOwn` remains discarded.
- Treat `ft=-1 Write(This.default_kevlar_base,true)` as a wrapper/bootstrap ownership marker unless direct counters say otherwise.

Next gate:
- Before a source fix, name the direct bucket expected to move: named write/set-front work, dyn-map get/set probes, IC slow hits, or lazy compile.
- Verify with `script#36`, `totalApply`, and the direct counter bucket. Do not accept a change that only improves an isolated microbench or an ambiguous perf leaf.

### Named-Write Duplicate-Path Validation

Status: measurement only; no source fix.

Hypothesis:
- The plain-object named-write path in `obj_set_prop` does an own-shape existing check, then may do a cross-tier dyn-map probe, then calls back into the full named-write front path, which can repeat own-shape/dyn-map checks before adding a new shape property.

Artifact:
- `.tmp/current/youtube-write-dup-attrib.*`
- Attribution-only: source instrumentation made the snapshot stale (`elapsed=126.31s`, `setup=97003ms`), so use script-internal counters.

`script#36` result:
- `setExisting calls=135124`, `scanSteps=109186`.
- `preExisting=51556`.
- `crossDyn probes=36620`, `crossDyn hits=4731`.
- Stable surrounding counters: `get=131217`, `set=83702`, `flags=48095`, `icSlow=68050`, `dynGet probes=376305`, `dynSet probes=312474`.

Read:
- The duplicate path is real and generic.
- It is likely a medium lever, not the whole latency answer. The duplicated work is meaningful but smaller than the full `script#36` property bucket.
- A possible fix is an "after own-miss" named-write path that preserves `__proto__`, proxy, inherited setter, and shape-add semantics while skipping duplicate own-shape/dyn-map checks.
- Acceptance gate: move `script#36 exec`, `totalApply`, `setExisting calls/scanSteps`, `crossDyn probes`, and ideally `dynGet probes` or `flags setFront`.

### Post-IC Rigor Checkpoint

Artifacts:
- `.tmp/current/youtube-rigorous-post-ic-clean.*`
- `.tmp/current/youtube-rigorous-post-ic-builtin.*`
- `.tmp/current/youtube-after-ic-probe-perf.*`
- `.tmp/current/youtube-after-ic-probe-perf.mapped.txt`
- `.tmp/current/youtube-after-ic-probe-perf.helper-callers.txt`
- `.tmp/current/youtube-rigorous-fresh.*`

Dirty-state caveat:
- Current runs are against the current runnable worktree, not a pristine checkout: `13` tracked source files remain dirty from earlier instrumentation/experiments.

Fresh low-overhead timing:
- `applyInlineScripts.done=25746ms`, `navigate.done=28153ms`, `browse.waitVideoFrame=28171ms`, `browse.renderFrameInitial=30570ms`.
- Page summary: `setup=1410ms`, `compile=4039ms`, `exec=17521ms`, `lazyCompile=2385ms`, `totalApply=25732ms`.
- `script#36` Kevlar remains the main bucket: `compile=1298ms`, `exec=13285ms`, `total=14584ms`, `lazyCompile=1884ms`.
- `script#25`: `exec=2845ms`, `lazyCompile=441ms`, `readyAsync=637ms`.
- `script#23` player: `compile=1981ms`, `exec=628ms`, `total=2609ms`.
- Video-frame wait is still not the long pole: it hit in `11ms` after navigation.

Fresh counter-enabled timing:
- `applyInlineScripts.done=26709ms`, `navigate.done=29771ms`, `browse.waitVideoFrame=29781ms`, `browse.renderFrameInitial=32156ms`.
- `script#36`: `compile=1252ms`, `exec=13768ms`, `total=15021ms`, `lazyCompile=1904ms`.
- `script#36` counters after the retained own-dyn IC probe:
  - `get=131216`, `set=83714`, `computedSet=19577`, `flags=48095`, `icSlow=68086`.
  - `dynGet calls=419797`, `probes=487062`, `dynSet calls=130990`, `probes=312572`.
  - `dynMap stringEq=131039`, name-hash calls `303409`, string-hash calls `53608`.
- The read-IC probe reduced `icSlow`, but broad dyn-map lookup/insert/probe work remains.

Post-fix perf-map read:
- Perf timing: `totalApply=26644ms`, `script#36 exec=13842ms`, `browse.renderFrameInitial=32056ms`.
- Leaf categories: `js-builtin=48.12%`, `managed-runtime=23.11%`, `native=16.96%`, `managed-js=6.40%`, `managed-app=2.95%`, `js-code=2.46%`.
- Top helper leaves remain property-heavy:
  - `B_has_own_property_lookup=9.02%`
  - `B_objDynMapGet=3.59%`
  - `B_objDictInsert=2.96%`
  - `B_obj_get_by_name=2.21%`
  - `B_objSetNamedObjectPropProtoSetter=2.16%`
  - `B_objGetShapeChain=2.13%`
  - `B_regexVmRun=1.99%`
  - `B_objDynMapEntryAt=1.59%`

Current read:
- The solid lead is first-run JS framework bootstrap through generic object/property machinery, not video decode and not a narrow helper.
- Any next source edit should target one named generic runtime path and must move `script#36 exec`, `totalApply`, and at least one direct counter group: dyn-map probes/string equality, `icSlow`, or property-helper perf share.
- If more attribution is needed first, add per-source-site counters for dyn-map get/set/probes/string equality and `hasOwnProperty`; perf unwinding alone is too noisy to identify every helper call site.

### Fresh Low-Overhead Recheck

Status: measurement only; no source edits.

Artifact:
- `.tmp/current/youtube-rigorous-fresh.*`

End-to-end:
- `elapsed=30.76s`, `applyInlineScripts.done=25812ms`, `navigate.done=28035ms`, `browse.waitVideoFrame=28046ms`, `browse.renderFrameInitial=30378ms`.
- Video wait hit in `7ms` after navigation, so media decode/frame availability is not the current long pole.
- Render after navigation costs about `2332ms`: `updateContent.layout=1928ms`, `renderSingleOnly=217ms`, `writePngOnly=65ms`.

Script budget:
- Summary: `setup=1612ms`, `compile=4093ms`, `exec=17297ms`, `lazyCompile=2378ms`, `scriptTotal=21411ms`, `totalApply=25798ms`.
- `script#36` Kevlar: `compile=1310ms`, `exec=13236ms`, `total=14547ms`, `lazyCompile=1910ms`.
- `script#25`: `exec=2744ms`, `lazyCompile=407ms`, plus `readyAsync=636ms`.
- `script#23`: `compile=1972ms`, `exec=646ms`, `total=2618ms`.

Current rigorous answer:
- The solid lead is JS apply, especially first-run `script#36` framework/bootstrap execution.
- Two measured levers remain:
  - wrapper/lazy compile/register cost around `ft=19105`, with one lazy body previously measured at `1742ms` and `25254` child stubs;
  - shared generic property machinery, visible in helper leaves and counters (`hasOwnProperty`, dyn-map lookup/insert/probes/string equality, named get/set, prop flags, prototype/accessor checks).
- Do not drive the next source edit from the old `ytcfg` attribution, raw `String`/`Number` counts, regex repeat counts, shape explosion, or video/decode path unless a fresh measurement links one of those to `script#36` wall time.

Lazy-wrapper code-read note:
- `baselineV4LazyCompile` compiles the pending function body, collects child lazy stubs, installs them, and removes the pending function.
- The dominant detail artifact split `ft=19105` as `compile=1596ms`, `shapeSync=20ms`, `installStubs=13ms`, so the seconds-scale cost is body compile/emitter work, not the stub-install write.
- The child refs are lexical children of the generated wrapper body, not an obvious transitive-recursion bug.
- Previous discarded checks already covered the simple wrong fixes: disabling deferral, eager `.call`/`.apply` IIFE compilation, and larger code buffers. A real fix here is likely a generic script/lazy-body code cache or a cheaper wrapper representation/emitter.

### Fresh Summary-Site Check

Artifact:
- `.tmp/current/youtube-rigorous-site25-summary.*`
- Summary-only JIT site attribution at `25ms`; still attribution-only because it adds overhead.

End-to-end:
- `elapsed=34.64s`, `totalApply=29507ms`, `navigate.done=31826ms`, `browse.waitVideoFrame=31835ms`, `browse.renderFrameInitial=34236ms`.
- Video-frame wait hit in `5ms` after navigation, so decode remains behind JS apply.

`script#36`:
- `compile=1264ms`, `exec=14920ms`, `total=16184ms`, `lazyCompile=3049ms`.
- Counters: `get=131217`, `set=83702`, `computedSet=19577`, `flags=48095`, `icSlow=86809`.
- Dynamic maps: `dynGet=411858/probes=475710`, `dynSet=130974/probes=312464`, `dynMap stringEq=127627`.
- Shape origins: `named=4163`, `namedOverflow=5`, `propFlags=1791`, `defineFlags=3427`; this is bounded, not the old shape explosion.

Source-site distribution:
- `ft=19105` module wrapper: `23.1%`.
- `ft=-1` main/top-level assignment: `18.0%`.
- `ft=1418` custom-elements/Polymer registration wrapper: `6.6%`.
- `ft=25000 D` Map cache helper: `5.6%`.
- `ft=20383` iterator wrapper: `3.7%`.
- `ft=45153` Polymer property registration: `2.4%`.

Current rigorous read:
- We do have a solid lead, but it is a generic runtime bucket: first-run framework bootstrap through object/property paths.
- The source samples are not narrow enough to justify another helper-specific experiment.
- The next kept source edit must name the runtime path first and reduce `script#36 exec`, `totalApply`, and one direct counter group such as `dynGet/probes`, `dynSet/probes`, `icSlow`, or property-helper perf share.

### Rigor Checkpoint

The current answer is not "no lead"; it is that the retained lead is a broad, measured runtime bucket rather than a one-off helper.

Clean wall-clock gate:
- First visible video is gated by script application.
- `applyInlineScripts.done=25870ms`, `navigate.done=28369ms`, `browse.waitVideoFrame=28379ms`, `browse.renderFrameInitial=30752ms`.
- Page scripts: `compile=4101ms`, `exec=17305ms`, `lazyCompile=2345ms`, `totalApply=25859ms`.
- `script#36` Kevlar: `compile=1366ms`, `exec=13331ms`, `lazyCompile=1882ms`, `total=14698ms`.

Measured runtime center:
- `script#36`: `obj_get_by_name=131216`, `obj_set_prop=83714`, `obj_get_prop_flags=48095`, `icSlow=86835`.
- Dynamic maps are active, not incidental: `dynGet=411916/probes=475713`, `dynSet=130990/probes=312532`, `dynMap stringEq=127571`.
- CPU helper leaves line up with this: `B_has_own_property_lookup`, `B_objDictInsert`, `B_objDynMapGet`, `B_obj_get_by_name`, `B_objSetNamedObjectPropProtoSetter`, `B_objDynMapEntryAt`.

Current source-owner read:
- Do not use the old `ytcfg`/`ft1036` perf caller as proof; generated-JIT unwinding made that attribution too noisy.
- The site-marker run points instead at generic framework bootstrap:
  - `ft=19105`: top-level Kevlar namespace-style writes (`_.foo = ...`).
  - `ft=1418`: custom-element registration wrapper.
  - `ft=25000`: `Map.get`/`Map.set` cache helper.
  - `ft=20383`: iterator wrapper.
  - `ft=45153`: Polymer property registration / `Object.assign`.

Next source edit gate:
- Name the bucket first.
- Keep the change only if it moves `script#36 exec`, `totalApply`, and a direct counter group such as `obj_set_prop`, `dynSet`, `dynGet`, `icSlow`, `shapeOrigins`, or helper perf share.
- A synthetic-only win is not enough for this phase.

### Rigorous Readback After Speculation Check

The current answer is not "no solid leads"; it is that the solid lead is broader than the earlier one-off helper experiments.

Current clean wall-clock lead:
- `.tmp/current/youtube-rigorous-current.*`
- `applyInlineScripts.done=25870ms`, `navigate.done=28369ms`, `browse.waitVideoFrame=28379ms`, `browse.renderFrameInitial=30752ms`.
- Page script budget: `compile=4101ms`, `exec=17305ms`, `lazyCompile=2345ms`, `totalApply=25859ms`.
- `script#36` Kevlar is the main bucket: `compile=1366ms`, `exec=13331ms`, `lazyCompile=1882ms`, `total=14698ms`.

Current runtime lead:
- Perf and builtin counters agree that object/property work is the hot runtime cluster.
- Perf helper leaves include `B_has_own_property_lookup=9.17%`, `B_objDictInsert=3.01%`, `B_objDynMapGet=2.75%`, `B_obj_get_by_name=2.47%`, `B_objSetNamedObjectPropProtoSetter=1.91%`.
- `script#36` builtin counters: `icSlow=86835`, `get=131216`, `set=83714`, `dynGet calls=411916/probes=475713`, `dynSet calls=130990/probes=312532`, `dynMap stringEq=127571`.
- Media decode is not the current long pole; `waitVideoFrame` follows navigation by about `6-10ms`.

Corrected source-owner read:
- The earlier `ytcfg`/`ft1036` attribution is not solid enough to drive a source fix.
- Filtered call counters did not show enough `ytcfg` calls in `script#36`, and generated-JIT perf unwinding is noisy around those small functions.
- The retained lead is generic framework bootstrap pressure through the object/property path.

Site-marker attribution:
- Artifact mined: `.tmp/current/youtube-rigorous-site-current.*`; attribution-only because site markers add overhead.
- In that run, `script#36` did `obj_get_by_name=131217`, `obj_set_prop=83702`, `obj_get_prop_flags=48095`, `ic_slow_get=86809`.
- Top interval-sampled functions by combined property-counter pressure:
  - `ft=19105`: top-level Kevlar wrapper / namespace writes, `631` samples, `get=23473`, `set=24582`, `flags=9126`, `ic=20873`.
  - `ft=1418`: custom-element registration wrapper, `Object.setPrototypeOf`, `Map.set`, `customElements.define.call`; `169` samples, `ic=8042`.
  - `ft=25000`: `Map.get`/`Map.set` cache helper; `148` samples, `ic=7955`.
  - `ft=20383`: iterator wrapper using `.next`, `.done`, `.value`; `101` samples, `ic=5163`.
  - `ft=45153`: Polymer property registration and `Object.assign`; `95` samples, `ic=4999`.
- Top dynamic call-count sites from `.tmp/current/youtube-callsite-counts-warm.*` align with this pattern: `String`, `Map.get`, iterator `.next`, `Number`, and decorator/metadata calls.

Next-fix criteria:
- A retained source fix should reduce `script#36 exec`, `totalApply`, and at least one direct counter bucket such as `icSlow`, dyn-map probes, or property-helper perf share.
- Do not pursue another narrow helper until a measurement links it to that seconds-scale wall bucket.

### Current Post-Safepoint Budget

Artifact:
- `.tmp/current/youtube-rigorous-current.*`
- Low-overhead timing only: `BROWSER_TRACE_BROWSE_TIMING=1`, `BROWSER_TRACE_SCRIPT_METRICS=1`, `JS_BASELINE_EXEC_TIMEOUT_MS=180000`.

End-to-end timing:
- Process: `elapsed=31.13s`, `user=42.56s`, `sys=2.44s`, `maxrss=2172328`.
- `applyInlineScripts.done=25870ms`.
- `navigate.done=28369ms`.
- `browse.waitVideoFrame=28379ms`.
- `browse.renderFrameInitial=30752ms`.

Script budget:
- Summary: `compile=4101ms`, `exec=17305ms`, `lazyCompile=2345ms`, `scriptTotal=21431ms`, `totalApply=25859ms`.
- `script#36` Kevlar: `compile=1366ms`, `exec=13331ms`, `total=14698ms`, `lazyCompile=1882ms`.
- `script#25`: `compile=1ms`, `exec=2758ms`, `total=2760ms`, `lazyCompile=402ms`.
- `script#23` player: `compile=1851ms`, `exec=625ms`, `total=2476ms`, `lazyCompile=34ms`.

Read:
- The main gate is still JS apply, especially `script#36` execution.
- Video decode is not currently the long pole: `waitVideoFrame` hits about `10ms` after navigation in this run.
- Initial render remains real at about `2.3-2.5s`, but it sits behind `25-27s` of JS apply.

### Current CPU Attribution

Artifact:
- `.tmp/current/youtube-rigorous-current-perf.*`
- JS/CoreCLR perf map: `/tmp/perf-1603016.map`.
- Attribution-only run: `elapsed=34.08s`, `script#36 total=15211ms`, `exec=13848ms`, `lazyCompile=1892ms`, `totalApply=26699ms`.

Manual map aggregation:
- Leaf categories:
  - `js-builtin=47.90%`
  - `unmapped=26.64%`
  - `managed-runtime=10.24%`
  - `managed-js=6.29%`
  - `managed-app=3.16%`
  - `js-code=2.47%`
- Top helper leaves:
  - `B_has_own_property_lookup=9.17%`
  - `B_objDictInsert=3.01%`
  - `B_objDynMapGet=2.75%`
  - `B_obj_get_by_name=2.47%`
  - `B_objSetNamedObjectPropProtoSetter=1.91%`
  - `B_objDynMapEntryAt=1.87%`
  - `B_objGetShapeChain=1.81%`
  - `B_regexVmRun=1.63%`

Helper caller aggregation:
- `JS_b4_ft1036_<b4-fn-1>` accounts for `34.39%` of total sample weight in helper leaves.
- `JS_b4_ft1038_<b4-fn-3>` accounts for `9.59%`.
- `JS_b4_ft1037_<b4-fn-2>` accounts for `2.97%`.
- Existing body dump `.tmp/current/yt-ft-current-perf/ft-1036.txt` shows `ft1036` is the tiny `ytcfg.data_` getter:
  - `(window.yt && yt.config_) || ytcfg.data_ || (ytcfg.data_ = {})`
- Top `B_has_own_property_lookup` callers:
  - `ft1036`: `7.21%` of total sample weight.
  - `ft1038`: `1.96%`.
- Caveat: the helper-caller aggregation depends on unwinding generated JIT frames and can include stale or nearby return addresses. Treat `ft1036` as a candidate, not proof.
- Code read correction: `B_has_own_property_lookup` is the JS `hasOwnProperty` intrinsic helper, not the named-read IC helper.

Read:
- This is a stronger lead than the previous narrow experiments: property helpers, JS `hasOwnProperty`, named lookup, and dyn-map probing dominate measured CPU.
- The exact JS call site for the `hasOwnProperty` helper still needs direct counter/site validation before a fix.

### Current Per-Script Counter Attribution

Artifact:
- `.tmp/current/youtube-rigorous-builtin-perf.*`
- Existing builtin counters only, no source edits.
- Attribution-only timing: `elapsed=32.43s`, `navigate.done=29587ms`, `waitVideoFrame=29597ms`, `renderFrameInitial=32050ms`.

Key scripts:
- `script#36`: `exec=13974ms`, `icSlow=86835`, `get=131216`, `set=83714`, `computedSet=19577`, `dynGet calls=411916`, `dynGet probes=475713`, `dynSet calls=130990`, `dynSet probes=312532`, `dynMap stringEq=127571`.
- `script#25`: `exec=2890ms`, `icSlow=24315`, `dynGet calls=103455`, `dynGet probes=126701`, `dynSet calls=16384`, `dynSet probes=41442`, `dynMap stringEq=41993`.
- `script#23`: `exec=689ms`, `icSlow=2393`; much smaller property pressure than `script#25`/`script#36`.

Current retained leads:
- Lead 1: property-helper CPU is the measured center. `B_has_own_property_lookup`, named lookup, and dyn-map probing are all visible; `ft1036`/`ytcfg.data_` is a candidate caller, not established cause.
- Lead 2: `script#36` runtime is still the wall-time center, and its counters show broad dyn-map/name lookup pressure. A kept fix must reduce `script#36 exec`, helper CPU share, and the relevant IC/dyn-map counters together.
- Lead 3: lazy compile remains a smaller measured bucket at about `1.9s` inside `script#36`; keep it in reserve unless the IC/property lead collapses.

Do not pursue next without new evidence:
- JS-level `hasOwnProperty.call` fast paths.
- Narrow global `String`/`Number` calls.
- Ordinary call stack-args trampoline.
- Regex cache tweaks.
- Shape demotion rules.
- Another JS-method `hasOwnProperty.call` fast path unless direct call-site counts prove it addresses the perf helper bucket.

Artifact:
- `.tmp/current/youtube-attribution-minperf.*`
- Run under `perf record -F 99 -g --call-graph fp` with `BROWSER_TRACE_BROWSE_TIMING=1`, `JS_PERFMAP=1`, `.NET perf maps`, and `JS_BASELINE_EXEC_TIMEOUT_MS=180000`.
- Process time: `elapsed=35.08s`, `user=45.01s`, `sys=3.41s`, `maxrss=2299592`.
- Perf captured `5792` samples; JS map `/tmp/perf-1576316.map` had `9139` symbols.

End-to-end timing:
- Fetch/decode before content: `loadUrlIntoState.fetchBytes=1652ms`.
- Parse-ahead scheduling: `loadContent.preparseScripts=291ms`.
- JS world setup: `applyInlineScripts.newWorld=1527ms`, `installModernDomCore=1612ms`.
- `script#23` player: `compile=3347ms`, `exec=663ms`, `total=4010ms`, `lazyCompile=39ms`.
- `script#25`: `compile=2ms`, `exec=2900ms`, `total=2902ms`, `lazyCompile=438ms`.
- `script#36` Kevlar: `compile=1267ms`, `exec=13760ms`, `total=15028ms`, `lazyCompile=2045ms`.
- Summary: `setup=1633ms`, `compile=5445ms`, `exec=18018ms`, `lazyCompile=2551ms`, `totalApply=28019ms`.
- Navigation/media/render: `navigate.done=31102ms`, `browse.waitVideoFrame=31112ms`, `browse.renderFrameInitial=33584ms`.
- Initial render after navigation also costs about `2465ms`.

Compile attribution:
- The previous preparse fix is still doing parser work ahead of time; the current large-script compile cost is BaselineV4 generation, not a parser cache miss.
- `script#23` compile: `lower=2370ms`, `emit=951ms`, `nodes=750232`, `deferBodies=true`.
- `script#36` compile: `lower=853ms`, `emit=340ms`, `nodes=3652785`, `deferBodies=true`.
- This makes BaselineV4 deferred-body lowering/analysis/emission a measured multi-second first-load target.

Perf read:
- Leaf categories: `js-builtin=31.27% cycles`, `unmapped=28.28%`, `managed-js=10.46%`, `managed-runtime=9.48%`, `kernel=6.10%`, `js-code=1.76%`.
- Compile path is visible inclusively: `compilePageScriptCore` about `11.96% cycles`, `compileBaselineV4` about `11.32%`, `compileFunctionBodyIntoSlot` about `8.26%`, `emitExpr/emitStmt` about `7.35%`.
- Top concrete helper leaf is `B_has_own_property_lookup=6.17% cycles`; property helpers collectively matter, but prior narrow helper experiments did not move page timing.

Current ranked leads:
- First: make deferred BaselineV4 actually avoid initial work over deferred bodies. The check is whether we can reduce the `script#23`/`script#36` initial `lower+emit` numbers without breaking lazy execution.
- Second: improve attribution inside `script#36 exec` before another helper fast path. The bucket is still `13-15s`, but previous narrow experiments were not high leverage.
- Third: render/layout after decoded frame is a later target. It is real at about `2.5s`, but JS apply is still the dominant first-frame gate.

## 2026-06-07 Guarded Global Constructor Calls

Status: investigated and reverted; no source fix retained.

Hypothesis:
- Warm call-site counts showed hot `script#36` plain one-arg calls to `Var(String)` (`24127`) and `Var(Number)` (`11699`).
- A guarded BaselineV4 fast word might avoid the no-this generic `fn_apply`/args-array path for unchanged global constructors.

Experiment:
- Temporarily added runtime-context slots for the bootstrapped `String` and `Number` constructor objects.
- Lowered only global `EVar "String"` / `EVar "Number"` one-arg plain calls, after `bindingRef` proved the name was global.
- Guard hit called `js_string_constructor` / `js_number_constructor_bootstrap` directly; guard failure used the existing generic fallback.

Validation while present:
- `dotnet build app/App.fsproj --no-restore` passed.
- `.tmp/current/global-ctor-fastpath-smoke.js` returned `true|true|true|true|true|true|true`, covering fast cases, zero-arg generic behavior, replaced globals, and local shadows.

YouTube evidence:
- First artifact `.tmp/current/youtube-global-ctor-fastpath.*` was polluted by QuoteLang runtime-extension rebuild:
  - `elapsed=94.93s`
  - `installModernDomCore=63714ms`
  - `totalApply=89776ms`
  - not comparable for first-frame latency.
- Comparable warm artifact `.tmp/current/youtube-global-ctor-fastpath-warm2.*`:
  - `elapsed=34.87s`
  - `script#36 compile=1235ms`, `exec=14231ms`, `total=15466ms`
  - `totalApply=28635ms`
  - `navigate.done=31969ms`
  - `browse.waitVideoFrame=31983ms`
  - `browse.renderFrameInitial=34485ms`
- Current warm baselines remain better/noise-band better, with `script#36 exec` about `13909-14019ms`, `totalApply` about `28000-28402ms`, and first rendered frame about `32633-33379ms`.

Conclusion:
- No page-level win; reverted and rebuilt successfully (`.tmp/current/build-after-global-ctor-fastpath-revert.*`).
- Do not re-chase narrow global `String(x)` / `Number(x)` direct calls without a new profile and explicit guard-hit/fallback counters.

## 2026-06-06 Current Preparse Health And Own-Dyn IC Probe

Status: investigated; no source fix retained from these diagnostics.

Preparse health check:
- Artifact: `.tmp/current/youtube-preparse-trace-current.*`.
- This run was cold/polluted by runtime setup (`elapsed=129.12s`, `setup=97187ms`), so do not use it as a latency comparison.
- The large-script preparse cache is healthy on the current YouTube bundle:
  - scheduled lengths: `618961`, `2480425`, `9807816`, `669933`
  - player `base.js` consumed with `wait=0ms completed=true`
  - Kevlar consumed with `wait=0ms completed=true`
- Compile profile after cache consumption:
  - `script#23`: parse `43us`, baseline `2768396us`, compile `2769ms`, exec `657ms`
  - `script#36`: parse `43us`, baseline `1113800us`, compile `1117ms`, exec `14091ms`, lazyCompile `1938ms`
- Read: the previous preparse fix still works. Remaining `script#23 compile` is BaselineV4 generation, not parse/cache miss. The dominant current target remains `script#36 exec`.

Named own-dyn IC fast-hit probe:
- Hypothesis: `script#36` still reports many `icSlow ownDyn` hits, so the named dynamic-map IC might be failing to hit.
- Temporary instrumentation counted two inline fast returns in the BaselineV4 named-read own-dyn path:
  - direct cached bucket pair hit
  - hash-probe hit after the cached pair index missed
- Artifact: `.tmp/current/youtube-own-dyn-ic-fast-probe.*`.
- This run was also cold (`elapsed=131.46s`, `setup=99819ms`), but the per-script counts are useful:
  - `script#36`: slow ownDyn `54557`, fast pair `113821`, fast hash `21751`
  - `script#25`: slow ownDyn `7880`, fast pair `46512`, fast hash `4383`
  - `script#23`: slow ownDyn `1161`, fast pair `517`, fast hash `0`
- Read:
  - The named own-dyn IC is working; there are more fast inline own-dyn returns than slow populations.
  - Residual `ownDyn` slow count is not proof of a broken cache.
  - Updating the cached pair index after hash-probe hits might save some probes, but `~22k` hash hits in `script#36` is unlikely to be a seconds-scale first-frame lever.
- The temporary probe was removed and `dotnet build app/App.fsproj --no-restore` passed.

## 2026-06-06 Script36 Profiling Follow-Up

Status: active direction; no source fix retained from these probes.

Expression-marker probe:
- Scoped the expression marker to the coarse top site from `.tmp/current/youtube-current-site-1ms.*`:
  - `JS_BASELINE_V4_TRACE_EXPR_FT=-1`
  - `JS_BASELINE_V4_TRACE_EXPR_STMT_SITE=1`
- Artifact: `.tmp/current/youtube-expr-top-stmt1.*`.
- The run was cold/polluted by stale snapshot rebuild work (`elapsed=135.35s`, `installModernDomCore=97398ms`), so it is not a timing comparison.
- Attribution did not split into a useful operation. The top-level `Write(This.default_kevlar_base,true)` bucket mostly became `ft=-1 site=22 kind=ExprDone detail=ExprDone`, still about `17.9%`.
- Read: `ExprDone` is an instrumentation boundary, not an optimization target. Do not optimize from this bucket without better nested attribution.

Managed/native perf probe:
- Ran warm YouTube with .NET perf maps:
  - `DOTNET_PerfMapEnabled=1`
  - `COMPlus_PerfMapEnabled=1`
- Artifact: `.tmp/current/youtube-dotnet-perf.*`.
- Warm timing:
  - `elapsed=35.10s`
  - `script#36 total=15185ms`, `exec=13807ms`, `lazyCompile=1974ms`
  - `applyInlineScripts.done=28353ms`
  - `navigate.done=30841ms`
  - `browse.waitVideoFrame=30852ms`
  - `browse.renderFrameInitial=33397ms`
- `perf report` still did not automatically symbolize `memfd:doublemapper`, but manual mapping against `/tmp/perf-1060857.map` mapped `988/1122` samples (`88.1%`).
- Top mapped managed buckets were diffuse:
  - `FSharpList.appendToFreshConsTail` about `2.3%`
  - `Js.Lang.Parser::peek` about `2.0%`
  - `Js.Lang.Lexer::atEnd` about `1.8%`
  - `Js.Lang.Lexer::nextToken` about `1.7%`
  - `Js.Lang.Ast+Expr::get_Tag` about `1.6%`
  - `Browser.Cascade+evalSingle` about `1.5%`
  - `Js.Compile.JsIR+Expr::get_Tag` and `JsAstToJsIR::lowerExpr` about `1.4%` each
  - `Js.Lang.Parser::binaryOp` about `1.3%`
- Read: managed/parser/CSS/render cost is present, but there is no single managed seconds-scale target. Continue with hot-script builtin/property breakdown before another source experiment.

Next diagnostic:
- Warm browse with:
  - `BROWSER_TRACE_BROWSE_TIMING=1`
  - `BROWSER_TRACE_BUILTIN_PERF=1`
  - `BROWSER_HOT_SCRIPT_MS=250`
- Goal: split `script#36` IC/property cost into own shape, own dyn-map, proto shape, proto dyn-map, accessor, missing, non-ordinary, dyn-map details, shape origins, and regex top buckets.

## 2026-06-06 Negative IC And Raw Site Sampling

Status: investigated and discarded negative/missing named-property IC for now; kept raw site sampling as a useful attribution method.

Negative IC result:
- A broad negative named-property IC is unsafe with the current one-cell IC layout.
- A negative result needs to guard all state that could make the miss become a hit:
  - receiver own shape for named fields,
  - receiver own dynamic map for computed/dyn-map inserts,
  - every prototype shape/dyn-map consulted during the miss.
- Receiver shape alone is insufficient because own dynamic-map inserts invalidate the receiver validity cell but do not change shape.
- The existing positive proto hit path caches the supplier/shape path differently; it does not provide enough guard slots for a general negative-chain cache.
- Conclusion: do not add a broad negative IC without a chain-validity or multi-guard IC representation. Narrow no-prototype/no-dyn-map cases are probably too small to be a YouTube latency lever.

Expression-marker result:
- Scoped probes:
  - `.tmp/current/youtube-ft19105-expr-site2.*`
  - `.tmp/current/youtube-ft191xx-expr-site2-samples.*`
- Result: still reported the wrapper/giant try body instead of nested actionable sites.
- Reason: the hot site is a `Try body=22175`; current expression markers do not split nested statements inside that body usefully.

Raw site sampling result:
- Artifact: `.tmp/current/youtube-rawsite-5ms.*`.
- Timing:
  - elapsed `36.73s`
  - `script#36 compile=1318ms`, `exec=15515ms`, `total=16834ms`, `lazyCompile=3107ms`
  - `applyInlineScripts.done=31646ms`
  - `browse.waitVideoFrame=33892ms`
  - `browse.renderFrameInitial=36353ms`
- Top raw positions in `script#36`:
  - `490` samples: `ft=-1 site=1 Expr Write(This.default_kevlar_base,true)`, mostly zero helper deltas.
  - `106` samples: `ft=20380 site=4 If Sequence(2)`.
  - `77` samples: `ft=1416 site=11 Call(Method,false,Read(Var(m).call,false),3)`.
  - `53` samples: `ft=24997 site=12 Assign(Var(l),Call(Construct,false,Var(h),0))`.
  - `51` samples: `ft=19102 site=2 Try body=22175`.
  - defineProperty, RegExp, Map/WeakMap helper, and Polymer-looking setup sites are present but individually sub-second at this sampling rate.

Read:
- This did not name one narrow helper with seconds-scale upside.
- The remaining `script#36` cost appears broad, with wrapper/lazy/call activation plus many sub-second framework setup sites.
- Next high-leverage work should either improve coarse wall attribution for the giant wrapper/body path or attack a generic mechanism shared across many sites, such as call dispatch/lazy dispatch, rather than adding another narrow helper fast path.

## 2026-06-06 Ordinary Call Stack-Args Trampoline

Status: investigated and reverted; no source fix retained.

Hypothesis:
- BaselineV4 ordinary calls build a transient JS args array and immediately unpack it in `fn_apply`.
- If that packaging cost was broad across the YouTube bundle, a framed direct stack-args trampoline could remove work from many call sites.

Experiment:
- Added a native `fn_apply_stack(fn, thisArg, argBasePtr, argCount)` trampoline.
- The trampoline decoded closures using the same rules as `fn_apply`, then pushed args directly from the Baseline value stack.
- Routed `compileCallFromStackWord` and `compileCallNoThisFromStackWord` through it.
- Constructors and `Function.apply` stayed on the existing array-based paths.

Validation while present:
- `dotnet build app/App.fsproj --no-restore` passed.
- Focused ordinary-call smoke returned `3|0:true|13|60|T:1:2:3:4|9:true|true`.
- Existing Function.prototype.call smoke returned `3|42|7|true|T:1:2:3:4|ok:true|true`.
- Full JS runtime suite passed `383/383`.

YouTube evidence:
- Warmup `.tmp/current/youtube-stackargs-warmup.*` was not comparable:
  - elapsed `94.24s`
  - `installModernDomCore=62761ms`
  - wrote the QuoteLang runtime extension.
- Comparable warm run `.tmp/current/youtube-stackargs-warm.*`:
  - elapsed `33.58s`
  - `script#36 total=15300ms`, `exec=13913ms`, `lazyCompile=1830ms`
  - `applyInlineScripts.done=28167ms`
  - `browse.waitVideoFrame=30724ms`
  - `browse.renderFrameInitial=33145ms`
- Previous post-canonical-key baselines:
  - `.tmp/current/youtube-dynmap-set-canonical-warm.*`: elapsed `33.15s`, `script#36 total=15202ms`, `exec=13916ms`, `applyInlineScripts.done=28000ms`, `renderFrameInitial=32633ms`.
  - `.tmp/current/youtube-dynmap-set-canonical-warm2.*`: elapsed `33.85s`, `script#36 total=15189ms`, `exec=13909ms`, `applyInlineScripts.done=28377ms`, `renderFrameInitial=33373ms`.

Conclusion:
- The trampoline passed correctness checks, but it did not improve `script#36 exec` or first-frame latency.
- Source was reverted and rebuilt successfully.
- Do not re-chase ordinary call args-array removal for YouTube without new evidence that packaging itself is a seconds-scale bucket.

## 2026-06-06 Dyn-Map Insert Canonical Keys

Status: retained as a small generic IC/dyn-map cleanup; not the main latency lever.

Change:
- `objDictInsert` now canonicalizes a dynamic-map key at insert/update time when `CurrentNameSymbol` proves the runtime string equals a registered named property.
- The map stores the name-table string and hash in that case; otherwise behavior is unchanged.
- Existing live entries that match by string are rewritten to the canonical string on update.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Focused smokes passed:
  - `dynmap-canonical-key-smoke.js` -> `20000`
  - `dynmap-proto-smoke.js` -> `1,7,3,1,2,7,11,true,false`
  - `descriptor-shape-semantics-smoke.js` -> `2:true:true:true:2:false:false:false:true:2`
- `--dombridge-callback-surface-test fetch-stream-youtube-byte-queue` passed.

YouTube evidence:
- Baseline `.tmp/current/youtube-builtin-breakdown-warm.*`:
  - `elapsed=33.85s`
  - `script#36 total=15259ms`, `exec=14019ms`
  - `icSlow=87682`, `ownDyn=55430`
  - `dynMapGet string=56631`, `stringEq=128099`
  - `browse.renderFrameInitial=33379ms`
- After patch warm 1 `.tmp/current/youtube-dynmap-set-canonical-warm.*`:
  - `elapsed=33.15s`
  - `script#36 total=15202ms`, `exec=13916ms`
  - `icSlow=86809`, `ownDyn=54557`
  - `dynMapGet string=49521`, `stringEq=127626`
  - `browse.renderFrameInitial=32633ms`
- After patch warm 2 `.tmp/current/youtube-dynmap-set-canonical-warm2.*`:
  - `elapsed=33.85s`
  - `script#36 total=15189ms`, `exec=13909ms`
  - `icSlow=86809`, `ownDyn=54557`
  - `dynMapGet string=49521`, `stringEq=127627`
  - `browse.renderFrameInitial=33373ms`

Read:
- This consistently removes about `873` own-dyn slow hits and about `7k` dynamic string-hash calls in `script#36`.
- First-frame/render timing is noise-level, so the next optimization still needs a larger `script#36` execution lever.

## Current Situation

Latest live playback boundary:
- Artifact `.tmp/current/youtube-relcmp-fix.*`.
- Command ended with signal 11 after `elapsed=126.23`.
- Generic relational fix is verified:
  - `undefined >= 0` is now false.
  - YouTube's omitted `AN(..., A=undefined)` media-slice length now falls back to `range.length`.
  - `indexInfo` slices now have real lengths: audio `len_371 range_259-629`, video `len_488 range_700-1187`.
- The old `len_undefined` / zero-length `indexInfo` failure is gone.
- Current blocker is later in UMP index parsing:
  - audio index parsing still throws `RangeError: Offset is outside the bounds of the DataView` with the real 371-byte slice.
  - no `SourceBuffer.appendBuffer`, no `[media] mse-append`, and no decoded frame before the signal 11 exit.
- Current failure boundary is therefore valid-length `indexInfo` DataView parsing -> queue drain / append, not omitted slice length.

Active probe:
- `fetch-stream-youtube-byte-queue` is a focused DOM callback surface test for the player-style path:
  - `fetch(...).body.getReader().read()` loop to EOF.
  - append host-backed `Uint8Array` chunks to a YouTube-style `JQ` queue.
  - widen adjacent views with `new Uint8Array(buffer, byteOffset, length + next.length)`.
  - split host-backed views and parse one-byte/five-byte KAI values through indexed reads and `DataView`.
- If this probe fails, fix the generic stream/typed-array/DataView path before another full YouTube run.
- If it passes, continue into actual UMP message handling and player error/reporting.

Latest verified source fix:
- Guarded DOM `tagName` / `localName` hidden cache for host-backed elements.
  - reason: current active-function sampling found a hot YouTube startup body repeatedly evaluating `c.href && c.tagName.toLowerCase() !== "img"`, and the old getter rebuilt tag-name JS strings from host chains on every read.
  - implementation: added hidden slots `domTagName=128` and `domLocalName=129`; positive host element handles cache immutable tag text and lowercase localName, while non-host objects keep the old uncached fallback.
  - validation:
    - `dotnet build app/App.fsproj --no-restore` passed.
    - `--dombridge-callback-surface-test element-tagname-localname` passed.
    - `--dombridge-surface-test` still reports the same known dirty-tree failures as before this change: created-elements `Element.append(...)`, buffer-backed fetch report 1102, Request internal slots, and network Request/Response/XHR.
  - warm YouTube measurement:
    - previous comparable current runs: `youtube-current-ftdump` `renderFrameInitial=32806ms`, `script#36 total=14812ms`; `youtube-current-jit-summary` `renderFrameInitial=33024ms`, `script#36 total=15252ms`.
    - new warm run 1 `youtube-dom-tagname-cache-guarded-warmup`: `elapsed=33.15`, `script#36 total=14523ms`, `applyInlineScripts.done=27326ms`, `navigate.done=30365ms`, `renderFrameInitial=32677ms`.
    - new warm run 2 `youtube-dom-tagname-cache-guarded-warm2`: `elapsed=32.95`, `script#36 total=14678ms`, `applyInlineScripts.done=27151ms`, `navigate.done=30131ms`, `renderFrameInitial=32519ms`.
  - read: small repeatable generic startup win, not the main solution; playback still needs decoded-frame proof and a bigger remaining latency lever.

Latest active validation:
- `TypedArray.prototype.set` now preserves host-backed immutable bytes for the safe full-buffer same-type case:
  - shape covered: `target = new Uint8Array(source.length); target.set(hostBackedSource.subarray(...))`.
  - implementation: when source/target constructors and element widths match, target offset is zero, target view covers the whole target buffer, and the source buffer is an unmaterialized host chain, `set` installs a retained `browser_buffer_slice` on the target ArrayBuffer instead of looping through `obj_get_by_val`/`obj_set_by_val` per byte.
  - mutation boundary remains copy-on-write: later indexed writes/DataView setters materialize the target ArrayBuffer through the existing materializer.
  - validation:
    - `dotnet build app/App.fsproj --no-restore` passed.
    - `--dombridge-callback-surface-test fetch-host-backed-typedarray-set-compact` passed.
    - `--dombridge-callback-surface-test fetch-stream-youtube-byte-queue` passed.
  - YouTube warm timing:
    - `script#36 total=15380ms`, `exec=14068ms`.
    - `navigate.done=30670ms`, `browse.renderFrameInitial=33088ms`.
    - early ready-async host byte reads dropped to `script#25 u8=3403`, `script#26 u8=1304`, from earlier notes around `4188`/`2079`.
  - Read: this is a real zero-copy/mutation-boundary fix, but not the main startup-latency lever.

Latest discarded experiment:
- Tried adding receiver-shape identity to own dyn-map IC de-duping.
- Reason:
  - `cacheOwnDynMap` de-duped entries by guard id, cached property key, and bucket pair index.
  - It did not include receiver shape, so different shapes with the same key and same pair index could overwrite each other in the four-entry polymorphic IC.
- Focused measurement:
  - Temporary polymorphic dyn-map named-read bench returned the same result (`2500000`).
  - Before: `elapsed=2.91s`.
  - After warm snapshot refresh: `elapsed=2.41s`.
- YouTube measurement:
  - First full run was cold/polluted by QuoteLang runtime-extension snapshot refresh and is not comparable.
  - True warm run `.tmp/current/youtube-own-dynmap-polyic-shape-warm2.*`: `elapsed=34.37s`, `script#36 total=15189ms`, `exec=13905ms`, `applyInlineScripts.done=28139ms`, `navigate.done=31169ms`, `browse.renderFrameInitial=33844ms`.
  - `script#36 icSlow ownDyn` stayed at `55432`, effectively unchanged from the previous hot path.
  - Previous comparable typed-array-set warm: `script#36 total=15380ms`, `exec=14068ms`, `navigate.done=30670ms`, `browse.renderFrameInitial=33088ms`.
- Read:
  - This can help an artificial collision pattern, but it does not move the YouTube IC counter or first-render latency.
  - Reverted; do not re-chase for YouTube without evidence that the page has this exact polymorphic bucket collision.

Previous discarded experiment:
- Tried rewriting the `has_own_property_lookup` builtin from recursive raw-address descriptor scanning to typed `Shape`/`JsObject` accessors with an iterative loop.
- Reason:
  - Native `perf` attribution after the previous revert showed mapped self samples led by `B_has_own_property_lookup` (`238` self samples, about `3.89%` of all samples).
  - The change was generic and targeted the runtime descriptor lookup path, not YouTube-specific code.
- Correctness validation:
  - `dotnet build app/App.fsproj --no-restore` passed before timing.
  - `.tmp/current/hasown-typed-scan-smoke.js` returned `false:true:false:true:false:true:true`.
  - `.tmp/current/hasown-lookup-smoke.js` returned `true:false:true:false:true:true:true`.
  - `.tmp/current/dynmap-proto-smoke.js` returned `1,7,3,1,2,7,11,true,false`.
- Measurement:
  - First run was cold because the runtime snapshot was stale after source edits; it timed out after `elapsed=120.54s` and is not comparable.
  - Warm run 1 `.tmp/current/youtube-hasown-typed-scan-warm2.*`: `elapsed=33.37s`, `script#36 total=15246ms`, `applyInlineScripts.done=27879ms`, `navigate.done=30540ms`, `browse.renderFrameInitial=32950ms`.
  - Warm run 2 `.tmp/current/youtube-hasown-typed-scan-warm3.*`: `elapsed=33.66s`, `script#36 total=15435ms`, `applyInlineScripts.done=28418ms`, `navigate.done=30842ms`, `browse.renderFrameInitial=33210ms`.
  - Previous comparable typed-array-set run: `script#36 total=15380ms`, `applyInlineScripts.done=28193ms`, `navigate.done=30670ms`, `browse.renderFrameInitial=33088ms`.
- Read:
  - Result is noise-level at best and regresses on the repeat.
  - Reverted; do not re-chase `hasOwnProperty` descriptor scan rewrites without stronger evidence or a materially different algorithm.

Previous discarded experiment:
- Tried compiling literal function expressions eagerly when invoked through immediate `.call` / `.apply`.
- Reason:
  - The 10ms site-marker run showed `script#36` top-level `Write(This.default_kevlar_base,true)` at `17.4%` of samples.
  - That bucket lined up with `script#36 lazyCompile=3080ms`, suggesting the large immediately-invoked Closure/YouTube wrapper was being compiled in the first-call lazy path.
- Focused smoke:
  - temporary `.call`/`.apply` smoke returned `pab:qcd:0:0:0:5`.
  - Immediate `.call` / `.apply` functions no longer triggered lazy compilation in the smoke, while an escaping returned function still behaved correctly.
- Measurement:
  - Warm artifact `.tmp/current/youtube-eager-call-iife-warm2.*`, elapsed `33.66s`.
  - `script#36 compile=3038ms`, `exec=12342ms`, `total=15380ms`, `lazyCompile=180ms`.
  - `applyInlineScripts.done=28545ms`, `browse.renderFrameInitial=33186ms`.
  - Previous comparable typed-array-set run had `script#36 total=15380ms`, `exec=14068ms`, `browse.renderFrameInitial=33088ms`.
- Read:
  - This mostly moved work from first-call lazy compilation into initial script compilation.
  - It did not improve script total or first render in a reliable way.
  - Reverted; do not re-chase eager `.call` / `.apply` IIFE compilation unless compile can be overlapped or otherwise reduced, not merely shifted.

Earlier discarded experiment:
- Tried using `CurrentNameSymbol` in `obj_get_prop_flags` to reuse the name-table hash instead of rehashing the lookup string.
- Correctness smokes passed:
  - `hasown-lookup-smoke.js` -> `true:false:true:false:true:true:true`.
  - `descriptor-shape-semantics-smoke.js` -> `2:true:true:true:2:false:false:false:true:2`.
  - `dynmap-proto-smoke.js` -> `1,7,3,1,2,7,11,true,false`.
- Measurement notes:
  - First two YouTube attempts were cold snapshot/QuoteLang extension rebuilds and timed out, so they are not comparable.
  - Comparable warm artifact: `.tmp/current/youtube-propflags-namehash-warm2.*`, elapsed `33.85s`.
  - Result: `script#36 total=15254ms`, `exec=13935ms`, `navigate.done=30851ms`, `browse.renderFrameInitial=33396ms`.
  - Previous comparable typed-array-set run: `script#36 total=15380ms`, `exec=14068ms`, `navigate.done=30670ms`, `browse.renderFrameInitial=33088ms`.
- Read:
  - The script#36 delta is only about 0.13s and overall page timing did not improve.
  - Reverted; do not re-chase property-flags string hashing without stronger attribution that it is multi-second.

- Fixed BaselineV4 JSIR post-increment/post-decrement lowering for property/index lvalues.
  - Root cause: `R.pos++` in the YouTube WebM byte reader was lowered like pre-increment for property lvalues, so `DataView.getUint8(R.pos++)` read the incremented offset and corrupted EBML parser state.
  - Generic fix: evaluate base/key once, convert the old value once, write `old +/- 1`, and return old numeric value.
  - Focused validation:
    - `dotnet build app/App.fsproj --no-restore` passed.
    - `--baseline-run .tmp/current/postupdate-smoke.js` returned `2:3:number:3:4:10:11:20:1:base,key`.
    - `--baseline-run .tmp/current/dataview-postupdate-smoke.js` returned `26:69:223:3`.
  - Full `--jsruntime-test` was stopped before reaching the new tests because it was still advancing through unrelated tests after several minutes; use the checked-in regression tests for the next full run.
  - YouTube validation:
    - Previous trace: `QR catch pos=-562949949987557 ... RangeError`.
    - After fix: no `QR catch`/`RangeError`; audio index parsing reaches repeated `iN view` entries and queues audio/video media slices through `old.Nn push-entry`.
    - Probe elapsed `131.81s`.
  - Current blocker moved downstream: queued media exists, but this run still did not show `SourceBuffer.appendBuffer`, host `mse-append`, or decoded-frame evidence.

- Added `fetch-host-backed-typedarray-set-compact`, covering the YouTube `HU` helper shape:
  - `source = hostBackedChunk.subarray(1, 4)`
  - `target = new Uint8Array(source.length)`
  - `target.set(source)`
  - assert `target.byteOffset === 0`, `target.buffer.byteLength === target.length`, copied bytes are correct, and source/target mutations remain independent.
- Results:
  - `dotnet build app/App.fsproj --no-restore` passed.
  - `--dombridge-callback-surface-test fetch-host-backed-typedarray-set-compact` passed, warm elapsed `2.81s`.
  - `--dombridge-callback-surface-test fetch-stream-youtube-byte-queue` passed, warm elapsed `2.91s`.
- Read:
  - The host-chain append/slice graph and `TypedArray.set(hostBackedView)` compact-copy path are not currently explaining the YouTube audio `RangeError`.
  - The next full trace should inspect `HU` return values and the WebM `EE.jN` parser state directly; QEs-only logs prove only that the pre-copy DataView view is valid.

Latest verified source fix:
- BaselineV4 ordered relational comparisons now preserve the unordered `NaN`/`undefined` case for `<=` and `>=`.
  - reason: the player uses `A >= 0 ? A : range.length`; omitted `A` must not satisfy `>= 0`.
  - implementation: added `jsLessOrEqual`; BaselineV4 maps `<=` to it and `>=` to operand-swapped `jsLessOrEqual`; Smi/Smi comparisons keep direct fast paths.
  - validation: `dotnet build app/App.fsproj --no-restore`; focused probe returned `false:true:false:630:630`; `--jsruntime-test` passed `381/381`, elapsed `59.10s`.

Previous verified source fix:
- Host immutable buffer chains now preserve append/slice structure as graph nodes.
  - reason: the intended zero-copy path is host immutable buffer chain -> ArrayBuffer hidden host backing -> subarray/slice/range views -> non-destructive append -> materialize only on mutation or explicit native byte-array read.
  - implementation: `SharedMemory` chain entries are now `SegmentList`, `SliceView`, or `AppendView`; `append` retains child chains, `slice` retains the source chain with a range, and native consumers can still flatten to `ArraySegment<byte>` lists without copying bytes.
  - validation: `dotnet build app/App.fsproj --no-restore`; `--dombridge-callback-surface-test fetch-host-backed-arraybuffer-slice-append`; `fetch-host-backed-uint8array`; `fetch-host-chain-decode`; `fetch-arraybuffer-mse`.

Previous verified source fix:
- `ArrayBuffer.prototype.slice` preserves host-backed immutable buffer-chain ranges.
  - reason: YouTube/media code can slice raw ArrayBuffers, not only typed arrays; before this, raw `ArrayBuffer.slice` was missing, so a zero-copy host chain could not reliably pass through ArrayBuffer range operations before Blob/MSE append.
  - implementation: added `js_array_buffer_slice`; mutable buffers copy into a fresh backing Arr, while host-backed immutable buffers call `browser_buffer_slice` and create a new hidden host-chain backed ArrayBuffer.
  - bug found/fixed: the first install used `JsEntityDef.methodBuiltin2`, which creates a plain function adapter and does not pass the receiver. The builtin received `start` as `thisArg` and returned `undefined`. The method is now installed with `defineNativeBuiltinMethodProperty2`, matching typed-array/DataView prototype methods.
  - validation: `dotnet build app/App.fsproj --no-restore`; focused JS smoke returned `4:4:99:4:2:[object ArrayBuffer]:false`; `--dombridge-callback-surface-test fetch-host-backed-arraybuffer-slice-append` passed.

Earlier verified source fix:
- Host-backed `DataView.getUint8` reads immutable ArrayBuffer chains.
  - reason: YouTube SABR/UMP parser code uses `DataView(...).getUint8(...)`; host-backed fetch chunks already worked through `Uint8Array` indexing and `DataView.getUint32`, but `getUint8` could fall through to zero when backing data was still host-backed.
  - validation: `dotnet build app/App.fsproj`; `--dombridge-callback-surface-test fetch-host-backed-uint8array`; `--chrome-render-jsruntime-test` passed `378/378`, elapsed `157.18s`.
  - live YouTube artifact `.tmp/current/youtube-getuint8-media.*`: repeated `googlevideo.com/videoplayback` UMP fetch responses and MSE create/attach/play cycles, but still no `appendBuffer`, no `[media] mse-append`, no decoded frame; process exited signal 11 after `150.79s`.
  - caveat: this live run is not a latency number (`applyInlineScripts.done=126091ms`) because source/snapshot state and tracing made it heavily perturbed.

Previous committed source fix:
- `134ad18 Use bulk copy for JS strings`.

Previous committed source fixes:
- `a14cb5e Index pseudo-element style matching`.

Earlier pseudo-element fix:
- Indexed pseudo-element style lookup is committed as `a14cb5e`.
  - before: `rootOptimized total=3932ms`, `pseudoMs=2642ms`, `styleMs=1023ms`, `renderFrameInitial=38503ms`.
  - after: `rootOptimized total=2029ms`, `pseudoMs=781ms`, `styleMs=1021ms`, `renderFrameInitial=37205ms`.
  - current later run: first layout about `2042ms`.
  - cause: optimized layout used indexed matching for normal element styles but still full-scanned the full ~20k-rule stylesheet twice per element for `::before`/`::after`.
  - validation: `dotnet build app/App.fsproj`; `--test` passed including new indexed/full-scan pseudo equivalence coverage.
- Map/Set object-key indexes are committed as `29ae0bb`.

Current high-leverage answer:
- Do not chase more small helper cleanup without new proof. The remaining latency is dominated by `script#36` execution, not layout or repeated-helper cache misses.
- Latest site-marker run after the pseudo fix:
  - artifact: `.tmp/current/youtube-current-site-markers-10ms.*`
  - `/usr/bin/time elapsed=40.97`
  - `applyInlineScripts.done=35864ms`
  - `browse.renderFrameInitial=40511ms`
  - `script#36 compile=1277ms`, `exec=18618ms`, `total=19895ms`, `lazyCompile=2950ms`.
- Largest concrete sampled regions:
  - top-level/default_kevlar_base setup: about `28%` function samples.
  - main/unknown top-level write: `13.6%`.
  - generated RegExp/table setup: `new RegExp(...)` `10.7%`; `Object.keys(...).join(...)` `9.3%`.
  - Polymer/custom-element metadata/class setup cluster: visible but split across bodies.
- Already discarded under these labels:
  - repeated RegExp cache: hits were real, no material page movement.
  - Object.keys one-pass: no win/slightly worse.
  - Array.join/sort/helper cleanup: noise.
  - dyn-map helper count shaving: not justified without wall-time proof.
- Next high-leverage step:
  - add coarse wall attribution inside `script#36` hot generated bodies/sites to separate one huge generated setup algorithm from broad BaselineV4/property/call overhead.
  - only implement the next fix after that attribution names a multi-second bucket.

Previous pseudo-element fix notes:
  - before: `rootOptimized total=3932ms`, `pseudoMs=2642ms`, `styleMs=1023ms`, `renderFrameInitial=38503ms`.
  - after: `rootOptimized total=2029ms`, `pseudoMs=781ms`, `styleMs=1021ms`, `renderFrameInitial=37205ms`.
  - cause: optimized layout used indexed matching for normal element styles but still full-scanned the full ~20k-rule stylesheet twice per element for `::before`/`::after`.
  - validation: `dotnet build app/App.fsproj`; `--test` passed including new indexed/full-scan pseudo equivalence coverage.

Current uncommitted source experiments:
- Opt-in `--wait-video-frame` browse flag plumbing.
- MediaSource instance tracing/debug hooks. Debug only; do not commit as a fix.
- Hot-script activation/property diagnostics. Debug only unless promoted to a generic diagnostic flag.
- `BROWSER_TRACE_LAYOUT_PROFILE=1` layout timing is generic and currently useful for the first-render bucket.

Current high-leverage latency read:
- Warm YouTube is still dominated by main JS execution in `script#36`, not media decode.
- The WeakMap object-key index was the first large steady-state reduction: warm `script#36 exec` moved from about `32.7-33.1s` down to `22.7s`, and initial render from about `62.6-63.2s` down to `53.2s`.
- The host-chain/DataView fix removed a later 50s-scale fetch-completion regression from the zero-copy path:
  - bad lazy-host-chain runs had `script#25`/`26`/`27.readyAsync` around `49-53s` and often timed out before `script#36`.
  - after the fix, staged warm run has `script#25.readyAsync=1187ms`, `script#26.readyAsync=289ms`, `script#27.readyAsync=284ms`, and reaches `script#36`.
  - full staged-state JS runtime suite passed: `377/377`.
- The custom-element registry fix removed another generic Polymer-heavy registration cost:
  - post-DataView staged warm baseline: `script#36 exec=23003ms`, `applyInlineScripts.done=42297ms`, `browse.renderFrameInitial=48443ms`.
  - cleaned final warm run: `script#36 exec=20270ms`, `applyInlineScripts.done=39761ms`, `browse.renderFrameInitial=46351ms`.
  - two earlier confirming runs before dead-code cleanup were in the same range: `script#36 exec=20523ms/20288ms`, `applyInlineScripts.done=39877ms/39215ms`, `renderFrameInitial=46069ms/45677ms`.
- Page-script parse-ahead is the next measured seconds-scale win:
  - same-build warm control with preparse disabled: `elapsed=48.27`, `applyInlineScripts.done=41225ms`, `browse.renderFrameInitial=47824ms`.
  - preparse enabled/no trace: `elapsed=43.97`, `applyInlineScripts.done=37281ms`, `browse.renderFrameInitial=43498ms`.
  - `script#36 compile` dropped from `4048ms` to `1287ms`; `script#36 total` dropped from `25070ms` to `22142ms`.
  - `script#23 compile` dropped from `4405ms` to `3226ms`.
- Incremental lazy shape-table sync is another measured seconds-scale win:
  - before: post-preparse/default warm had `applyInlineScripts.done=37129-37281ms`, `browse.renderFrameInitial=43498-43499ms`, `script#36 lazyCompile=4209-4243ms`.
  - after: final exact-source warm run has `applyInlineScripts.done=33360ms`, `browse.renderFrameInitial=41827ms`, `script#36 lazyCompile=2034ms`.
  - lazy split proved the problem was shape sync, not child-stub installation: sync time dropped from `3390ms` to `19ms` in traced callbacks.
- After incremental lazy shape sync, the next high-leverage target is still `script#36` execution attribution or the remaining `~1.6s` large lazy body compile, not fetch-completion dispatch or more small byte-buffer cleanup.
- First-render layout had one real generic win:
  - pseudo-element matching bypassed the stylesheet index and repeatedly scanned the full YouTube stylesheet.
  - indexed pseudo matching reduced pseudo work from `2642ms` to `781ms` and first layout from `3932ms` to `2029ms`.
  - remaining first layout is now about `2s`, so the larger lever is again `script#36` execution, not more layout micro work unless profiling names another seconds-scale sub-bucket.
- Current-source 10ms JIT attribution after the indexed pseudo fix:
  - artifact: `.tmp/current/youtube-current-jit-site-10ms.*`
  - `script#36 compile=1115ms`, `exec=17595ms`, `total=18710ms`.
  - function-level samples still cluster in top-level/default_kevlar_base setup (`ft=19093`, `28.3%`), generated RegExp/table setup (`ft=25350`, `12.2%`), and Polymer/custom-element metadata/class setup (`ft=1416`, `ft=24988 D`, `ft=20371`, `ft=45141`).
  - This run missed `JS_BASELINE_V4_TRACE_SITE_MARKERS=1`, so use the earlier site-marker run for concrete source-site names and include that flag in the next attribution pass.
  - The repeated-RegExp cache and Object.keys/Array.join experiments remain discarded; the unresolved question is whether the one huge unique alternation compile is seconds-scale, or whether the larger fix is metadata/call/property dispatch in Polymer setup.
- The latest committed generic runtime fix attacks a sampled `Map.set`/Polymer setup bucket:
  - Existing `Map`/`Set` had string-key indexes but object/function/array keys still used linear backing-array scans.
  - `WeakMap` already had an object-key index; the fix adds equivalent hidden object-index tables for ordinary `Map` and `Set`.
  - Validation passed: `dotnet build app/App.fsproj`, `--chrome-render-jsruntime-test` `378/378`.
  - Warm YouTube after the fix:
    - run 1: `elapsed=39.58`, `applyInlineScripts.done=32302ms`, `browse.renderFrameInitial=39131ms`, `script#36 exec=16546ms`.
    - run 2: `elapsed=39.07`, `applyInlineScripts.done=32223ms`, `browse.renderFrameInitial=38644ms`, `script#36 exec=16939ms`.
  - Caveat: live YouTube served different Kevlar bundle variants, so exact deltas are not a perfect A/B; still, this is a generic algorithmic fix tied to a sampled hot bucket and movement is seconds-scale.

Current media/playback status:
- Recent corrected YouTube trace reaches MSE creation, object URL attach, `play()`, and `addSourceBuffer`.
- Earlier "no addSourceBuffer" reads were caused by tracing the prototype; this bridge installs MediaSource methods as own instance methods.
- YouTube creates WebM audio/video source buffers.
- Unsupported AV1 `addSourceBuffer` attempts still throw `NotSupportedError`; DOM event dispatch now keeps later listeners/tasks from being aborted by those throws.
- Local MSE bridge append/decode regression now passes again.
- Live YouTube still has no current evidence of `googlevideo`/`videoplayback` segment fetch, `appendBuffer`, `mse-append`, or decoded-frame output.
- Treat current live YouTube as blocked between source-buffer setup and media segment request/append until a fresh live trace proves otherwise.

Latest fixed-wait YouTube probe after restoring the decoder binary:
- Command shape: `BROWSER_TRACE_BROWSE_TIMING=1 --browse youtube --wait 10000`
- `/usr/bin/time`: `elapsed=72.80`
- `navigate.done=58410ms`
- `browse.wait=68424ms`
- `browse.renderFrameInitial=72412ms`
- Screenshot: `.tmp/current/youtube-fixed-wait-after-decoder/browse-initial.png`
- Read: screenshot shows player UI/image, but decoded video is not proven.

Latest media trace:
- Command shape: `BROWSER_TRACE_BROWSE_TIMING=1 JS_BASELINE_EXEC_TIMEOUT_MS=120000 JS_BROWSER_TRACE_YT_APP_CREATE=1 JS_TRACE_MEDIA=1 --browse youtube --wait 10000`
- `/usr/bin/time`: `elapsed=82.02`
- `applyInlineScripts.done=62265ms`
- `navigate.done=65231ms`
- `browse.wait=75240ms`
- `browse.renderFrameInitial=81567ms`
- Trace showed:
  - `[media] mse-create`
  - `[media] mse-attach`
  - `[media] play`
  - MediaSource `sourceopen` dispatch
  - WebM `addSourceBuffer` for audio and video
- Trace did not show:
  - `googlevideo`
  - `videoplayback`
  - `appendBuffer`
  - `mse-append`
  - decoded video frame

## Active Experiments

### A13. Host immutable buffer chain graph

Status: verified source fix; no fresh live YouTube playback proof yet.

Hypothesis:
- The zero-copy byte path should be a graph of immutable host buffers, range views, and appends.
- The previous host chain avoided byte copies, but `slice` created new segment descriptors and `append` flattened child segment lists into a new flat chain.
- Keeping `SliceView` and `AppendView` nodes should preserve non-destructive composition through Blob/MSE paths until JS mutation explicitly materializes an ArrayBuffer.

Implementation:
- Replaced flat host-chain entries in `engine/SharedMemory.fs` with immutable graph nodes:
  - `SegmentList` for original host-owned immutable byte segments.
  - `SliceView` for range views over an existing chain.
  - `AppendView` for non-destructive concatenation of two retained child chains.
- `releaseImmutableBufferChain` now releases child chain references recursively.
- `immutableBufferChainByteAt`, `immutableBufferChainSegments`, and `readImmutableBufferChain` now traverse the graph.
- Native consumers such as MSE still receive `ArraySegment<byte>` lists and only copy when they explicitly request a byte array.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-host-backed-arraybuffer-slice-append` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-host-backed-uint8array` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-host-chain-decode` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-arraybuffer-mse` passed.

Read:
- This implements the requested append/subarray/slice graph at the host immutable-buffer layer.
- JS-visible ArrayBuffer state still uses hidden `arrayBufferHostChain/Offset/Length` metadata; mutation still goes through the existing materialize-on-write path.
- This is a generic zero-copy infrastructure fix, not proof that YouTube reaches `SourceBuffer.appendBuffer`.

### A12. Zero-copy `ArrayBuffer.prototype.slice`

Status: verified source fix; no fresh live YouTube playback proof yet.

Hypothesis:
- The zero-copy byte path must be a graph of immutable host chains, ranges, and appends.
- Typed-array `subarray`/`slice` already had partial host-chain support, but raw `ArrayBuffer.prototype.slice` was missing.
- Media parsers or Blob/MSE plumbing that slice raw ArrayBuffers could either fail outright or force flattening before append.

Implementation:
- Added `createJsArrayBufferSliceBuiltin`.
- Mutable backing Arr source:
  - clamps `start`/`end` and copies bytes into a fresh ArrayBuffer.
- Host-backed immutable source:
  - validates hidden `arrayBufferHostChain`, offset, and length metadata.
  - creates a new host-chain range with `browser_buffer_slice`.
  - stores the new chain metadata in hidden slots and leaves mutable `arrayBufferData` undefined until mutation.
- Installed the prototype method with `defineNativeBuiltinMethodProperty2`.
  - The first implementation used `JsEntityDef.methodBuiltin2`; that was wrong because it creates a plain function adapter and drops the receiver.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --run .tmp/current/arraybuffer-slice-smoke.js` returned:
  - `4:4:99:4:2:[object ArrayBuffer]:false`
- `JS_SNAPSHOT_AUTO=0 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test fetch-host-backed-arraybuffer-slice-append` passed.
  - The test fetches host-backed bytes, slices the raw chunk buffer into head/raw/tail ranges, mutates the original and a slice, and verifies `Blob([head, raw, tail]).arrayBuffer()` sees the expected copy-on-write bytes while public implementation names stay absent.

Read:
- This closes a real zero-copy graph gap: raw ArrayBuffer ranges can now stay as host-chain views until mutation.
- This still is not proof of YouTube first decoded frame; next live work needs to rerun the watch page/media trace from this faster, cleaner byte path.

### A11. Host-backed `DataView.getUint8`

Status: verified source fix, playback still blocked later.

Hypothesis:
- The zero-copy fetch path wraps immutable host buffer chains in ArrayBuffers.
- YouTube's SABR/UMP media parser uses byte-level `DataView.getUint8` reads.
- `Uint8Array` indexing and `DataView.getUint32` already handled host-backed chunks, but `DataView.getUint8` did not; it could read missing `__arrayBufferData` and return zero.

Implementation:
- Updated `createJsDataViewGetUint8Builtin` so both fast slot layouts and the slow fallback read `__arrayBufferHostChainId`, `__arrayBufferHostOffset`, and `__arrayBufferHostLength`.
- When host metadata is valid and the byte index is in range, the builtin reads the byte through `browser_buffer_u8`.
- Preserved materialization-on-mutation behavior; this only fixes immutable reads before mutation.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused guard passed: `--dombridge-callback-surface-test fetch-host-backed-uint8array`.
  - The test now asserts `DataView.getUint8` on the original host-backed chunk and on a subarray-offset view, before and after indexed mutation materializes backing data.
- Broader suite passed: `--chrome-render-jsruntime-test`, `378/378`, elapsed `157.18s`.

Live YouTube result:
- Artifact: `.tmp/current/youtube-getuint8-media.*`
- Reached repeated `googlevideo.com/videoplayback` SABR/UMP fetch responses (`application/vnd.yt-ump`, including 771257-byte and 331086-byte bodies).
- Repeated MSE create/attach/play cycles continued.
- Still no observed `appendBuffer`, no `[media] mse-append`, and no decoded frame.
- Process exited with signal 11 after `150.79s`.
- This run is not a latency comparison: `applyInlineScripts.done=126091ms` due source/snapshot/tracing perturbation.

Read:
- This was a real generic zero-copy correctness fix and moves the suspected failure point later.
- Next playback work should instrument parser/reset behavior after host-backed chunk reads, with minimal tracing, and separately chase the signal-11 crash.

### A10. Bulk `Str.copy` lowering with LowCodeGen `MemCopy`

Status: verified for this commit.

Hypothesis:
- YouTube still spends most time executing `script#36`.
- Native perf with `JS_PERFMAP=1` showed `B_js_add_slow` as the top self bucket at `9.06%`.
- `js_add_slow` string concat allocates a flat destination string and calls `Str.copy` twice.
- The old `Str.copy` lowering emitted a W16 per-code-unit loop, so generic string concat/copy was much slower than necessary.

Implementation:
- Added LowCodeGen `LowBuiltin "MemCopy"` lowering to `rep movsb`.
- Preserves `RDI`/`RSI`; uses `RCX` as byte count and returns zero in `RAX`.
- Replaced `Str.copy` W16 loop lowering with UTF-16 payload byte address calculation:
  - `src + 4 + (srcOff << 1)`
  - `dst + 4 + (dstOff << 1)`
  - `byteLen = len << 1`
- Existing `Str.copy` call sites copy into newly allocated destination strings, so the non-overlap memcpy path matches current use.

Focused benchmark:
- before:
  - `append-small dt=1967ms`
  - `pair-concat dt=65ms`
  - `build-url-ish dt=41ms`
- after, hot, with discarded regex split-chain behavior removed:
  - `append-small dt=64ms`
  - `pair-concat dt=41ms`
  - `build-url-ish dt=31ms`
  - `/usr/bin/time elapsed=1.45`

YouTube result:
- First run after source change rewrote the QuoteLang runtime extension and is not end-to-end comparable:
  - artifact `.tmp/current/youtube-memcopy-warm.*`
  - `elapsed=96.68`
  - `setup=63127ms`
  - `applyInlineScripts.done=90733ms`
  - `browse.renderFrameInitial=95997ms`
  - `script#36 exec=13478ms`
- Comparable warm run:
  - artifact `.tmp/current/youtube-memcopy-warm2.*`
  - `elapsed=33.18`
  - `applyInlineScripts.done=28119ms`
  - `browse.performNavigate=30258ms`
  - `updateContent.layout=2078ms`
  - `browse.renderFrameInitial=32747ms`
  - `script#36 compile=1308ms`, `exec=13521ms`, `total=14830ms`, `lazyCompile=1991ms`
- Recent low-overhead warm comparisons:
  - `.tmp/current/youtube-map-object-index-warm2.*`: `elapsed=39.07`, `applyInlineScripts.done=32223ms`, `browse.renderFrameInitial=38644ms`, `script#36 exec=16939ms`.
  - `.tmp/current/youtube-perfmap-native.*`: `elapsed=40.16`, `applyInlineScripts.done=32990ms`, `browse.renderFrameInitial=38879ms`, `script#36 exec=17264ms`.

Validation:
- `dotnet build app/App.fsproj` passed after removing the discarded regex split-chain behavior.
- Focused concat smoke passed after removing the regex behavior experiment.
- Current-tree full app test passed `378/378`, elapsed `183.96s`.

Conclusion:
- This is a real generic seconds-scale improvement on the path from snapshot load to first render.
- This fix is scoped to `compiler/CodeGen/LowCodeGen.fs`, `compiler/QuoteLang/Compile.fs`, and notes.
- The dirty regex trace diagnostics and `.tmp` artifacts are not part of this fix.

### A9. Large alternation regex VM split-chain skip

Status: investigated; not a YouTube latency fix. Behavior experiment has been removed from source.

Hypothesis:
- The 10ms site-marker sampler repeatedly pointed at generated HTML entity setup in `script#36`, especially `Object.keys(...).join(...)` and `new RegExp(...)`.
- YouTube's huge entity alternation might be spending seconds either compiling or executing the regex.

Evidence:
- Exact extracted entity pattern:
  - length `18390`
  - pipes `2126`
  - exact `new RegExp(p, "g").test("&amp;")`: `183ms`
- Full isolated decoder before the VM experiment:
  - setup `344ms`
  - plain no-entity replace loop `205ms`
  - encoded replace loop `33331ms` for 100 calls
- Split benchmark before the VM experiment:
  - `testBig=13309ms`
  - `bigString=8095ms`
  - `bigCb=8099ms`

Experiment:
- In the regex VM `SPLIT` instruction, skip chained alternation branches whose first branch starts with consecutive literal `CHR` bytecode that cannot match the current string position.
- This preserves alternation order because it only skips branches proven impossible by their literal prefix.

Validation:
- `dotnet build app/App.fsproj` passed.
- Regex smoke passed for the exact large entity regex plus ordinary alternation, `?`, and `*` cases.
- Full app test passed: `378/378`.

Microbench result:
- Split benchmark:
  - `testBig=13309ms -> 2623ms`
  - `bigString=8095ms -> 1505ms`
  - `bigCb=8099ms -> 1516ms`
- Full decoder:
  - encoded replace loop `33331ms -> 7279ms`

YouTube result:
- Baseline artifact `.tmp/current/youtube-current-site-markers-10ms.*`:
  - `elapsed=40.97`
  - `applyInlineScripts.done=35864ms`
  - `browse.renderFrameInitial=40511ms`
  - `script#36 compile=1277ms`, `exec=18618ms`, `total=19895ms`, `lazyCompile=2950ms`
- Experiment artifact `.tmp/current/youtube-regex-splitchain-site-10ms.*`:
  - `elapsed=41.67`
  - `applyInlineScripts.done=36405ms`
  - `browse.renderFrameInitial=41168ms`
  - `script#36 compile=1356ms`, `exec=19177ms`, `total=20534ms`, `lazyCompile=3244ms`

Conclusion:
- The regex VM path is a real isolated pathology, but it does not materially move the current YouTube watch-page latency.
- Do not keep chasing generated HTML entity regex execution as the next YouTube lever without new evidence.
- The remaining high-leverage target is still coarse/native wall attribution inside `script#36` top-level/default_kevlar_base and Polymer/custom-element setup.

### A8. Map/Set object-key indexes

Status: committed as `29ae0bb Index Map and Set object keys`.

Hypothesis:
- The 10ms `script#36` sampler showed `Map.set`/Polymer setup as a concrete hot site.
- The collection runtime indexed string keys for `Map`/`Set`, but object/function/array keys still used linear scans over backing arrays.
- YouTube/Polymer setup commonly uses object/function keys in collection metadata, so ordinary `Map`/`Set` object keys need the same indexed path as `WeakMap`.

Implementation:
- Added hidden slots for `mapObjectIndex` and `setObjectIndex`.
- Reused `weakCollectionObjectKey` to assign stable hidden string keys to object-like values.
- `Map.get/has/set/delete` and `Set.has/add/delete` consult object-index tables after the existing threshold.
- Delete/clear rebuild or clear the object indexes like the existing string indexes.

Validation:
- `dotnet build app/App.fsproj` passed.
- `--chrome-render-jsruntime-test` passed `378/378`, elapsed `97.85s`.
- Added regression: `strict v4 Map and Set object indexes track overwrite delete and GC`.

Measurements:
- First run after the source change rebuilt/saved the QuoteLang runtime extension, so end-to-end timing was not comparable:
  - `elapsed=102.65`, `setup=63312ms`, `applyInlineScripts.done=95015ms`, `script#36 exec=17187ms`.
- Comparable warm run 1:
  - `elapsed=39.58`, `applyInlineScripts.done=32302ms`, `browse.renderFrameInitial=39131ms`.
  - `script#36 compile=1249ms`, `exec=16546ms`, `total=17795ms`, `lazyCompile=1888ms`.
- Comparable warm run 2:
  - `elapsed=39.07`, `applyInlineScripts.done=32223ms`, `browse.renderFrameInitial=38644ms`.
  - `script#36 compile=1351ms`, `exec=16939ms`, `total=18290ms`, `lazyCompile=1932ms`.
- Baseline before this fix, after incremental lazy shape sync:
  - `elapsed=42.29`, `applyInlineScripts.done=33360ms`, `browse.renderFrameInitial=41827ms`.
  - `script#36 compile=1255ms`, `exec=18199ms`, `total=19454ms`, `lazyCompile=2034ms`.

Caveat:
- Live YouTube served different Kevlar bundle variants across these runs. Treat the exact delta as directional, not a perfect A/B.
- The fix is still worth keeping because it removes a clear O(N) object-key collection path and the measured warm page movement is seconds-scale.

### A7. Incremental BaselineV4 lazy shape-table sync

Status: committed as `ef83f92 Sync only new compile-time shapes`.

Hypothesis:
- BaselineV4 lazy callbacks compile small function bodies but repeatedly call `syncShapeTable`.
- `syncShapeTable` rewrites all managed shape descriptors in the compile registry on every sync.
- For YouTube, many lazy callbacks create only one new shape, so full-registry resync makes callback cost grow with total managed shapes.

Evidence:
- Warm split trace before the fix:
  - `script#36 lazyCompile=4299ms`
  - page lazy compile total `5559ms`
  - traced callbacks total `elapsed_ms=5394`, `compile_ms=1807`, `sync_ms=3390`, `install_ms=11`
  - largest callback `ft=19091`: `elapsed=1641ms`, `compile=1609ms`, `sync=20ms`, `install=11ms`, `childStubs=25254`
- Read:
  - Child-stub installation is not the big cost.
  - The repeated shape sync is the seconds-scale bucket.

Implementation:
- In `syncShapeTable`, compute `currentCount` from runtime `ShapeCount` at sync entry.
- Filter to `shapesToSync` where `shape.Id >>> 8 >= currentCount`.
- Assign overflow blocks and write descriptors only for `shapesToSync`.
- Keep `newCount = max nextCounter (max totalEntries currentCount)` so runtime allocation remains above managed shapes and existing overflow blocks remain retained.

Measurements:
- Refresh run with temporary split trace after the fix:
  - `script#36 compile=1181ms`, `exec=18252ms`, `total=19433ms`, `lazyCompile=1908ms`
  - page lazy compile total `2410ms`
  - traced callbacks total `elapsed_ms=1891`, `compile_ms=1766`, `sync_ms=19`, `install_ms=94`
- Warm no-trace run:
  - `/usr/bin/time elapsed=40.56`
  - `applyInlineScripts.done=33347ms`
  - `browse.renderFrameInitial=40157ms`
  - `script#36 compile=1327ms`, `exec=18082ms`, `total=19410ms`, `lazyCompile=1912ms`
  - page lazy compile total `2445ms`
- Final exact-source warm run after removing temporary split trace:
  - `/usr/bin/time elapsed=42.29`
  - `applyInlineScripts.done=33360ms`
  - `browse.renderFrameInitial=41827ms`
  - `script#36 compile=1255ms`, `exec=18199ms`, `total=19454ms`, `lazyCompile=2034ms`
  - page lazy compile total `2530ms`

Validation:
- `dotnet build app/App.fsproj` passed.
- `--chrome-render-jsruntime-test` passed: `377/377`, `/usr/bin/time elapsed=162.56`.

Next:
- Do not keep the temporary lazy split trace in source; the proof is captured here.
- Remaining candidates: the `~1.6s` `ft=19091` body compile and better attribution inside the remaining `script#36 exec`.
- Post-fix site-marker attribution still shows generated regex setup (`new RegExp(...)` and `Object.keys(...).join(...)`) as the largest concrete source region, but the one-pass `Object.keys` experiment in D18 did not move timing.

### A6. Large page-script parse-ahead for BaselineV4

Status: committed as `7d965c6 Preparse large page scripts`.

Hypothesis:
- YouTube's main page load still pays several seconds parsing very large classic scripts on the critical script-application path.
- The browser fetches all parser-blocking scripts before DOM/bridge setup, so large script parsing can be overlapped with other page setup and runtime snapshot load.
- The normal compiler can consume the exact same source string's parsed AST later, preserving script behavior.

Implementation:
- `BrowserApp.loadContent` clears any previous preparse map after script fetch, then schedules large non-module scripts.
- `Compile.preparsePageScripts` stores `Task<Result<Program, exn>>` by exact source string in a concurrent dictionary.
- `compileWithFunctionsCore` and browser `compilePageScriptCore` both call `parseWithPreparseCache`.
- Parser mutable temp/private-field state is now thread-local so concurrent parser tasks do not share counters/maps.
- Gate is default-on for large scripts with `JS_BASELINE_V4_PREPARSE=0` as the opt-out; default size threshold is `500000` chars via `JS_BASELINE_V4_PREPARSE_MIN_LENGTH`.

Measurements:
- Initial refresh after wiring page-script consumption rebuilt the runtime snapshot and is not end-to-end comparable, but proved cache consumption:
  - `b4-preparse consume len=2480425 wait=0ms completed=true`
  - `b4-preparse consume len=9807833 wait=0ms completed=true`
  - `script#23 compile=2676ms`, `total=3356ms`
  - `script#36 compile=1100ms`, `total=21896ms`
- Same-build warm A/B:
  - preparse disabled: `/usr/bin/time elapsed=48.27`, `applyInlineScripts.done=41225ms`, `browse.renderFrameInitial=47824ms`.
  - preparse enabled, no trace: `/usr/bin/time elapsed=43.97`, `applyInlineScripts.done=37281ms`, `browse.renderFrameInitial=43498ms`.
  - delta: about `3.9s` off inline script application and about `4.3s` off first render.
- Default-on warm run after snapshot refresh, without explicitly setting `JS_BASELINE_V4_PREPARSE`:
  - `/usr/bin/time elapsed=43.97`, `applyInlineScripts.done=37129ms`, `browse.renderFrameInitial=43499ms`.
  - `script#36 compile=1288ms`, `exec=20969ms`, `total=22258ms`, `lazyCompile=4243ms`.
- Main bundle:
  - disabled `script#36 compile=4048ms`, `exec=21021ms`, `total=25070ms`, `lazyCompile=4359ms`.
  - enabled `script#36 compile=1287ms`, `exec=20854ms`, `total=22142ms`, `lazyCompile=4209ms`.
- Player bundle:
  - disabled `script#23 compile=4405ms`, `total=5085ms`.
  - enabled `script#23 compile=3226ms`, `total=3917ms`.

False starts / caveats:
- First implementation only wired `compileWithFunctionsCore`; browser page scripts use `compilePageScriptCore`, so scheduled parses finished but were never consumed.
- `JS_BASELINE_V4_DEFER_BODIES=0` is not a substitute: it broke the player bundle with `push_catch references unknown handler continuation: K_B214$1` and only moved lazy cost into compile.
- This is not a complete page-load solution; `script#36 exec` remains around `20-21s` and lazy compile remains around `4-5s`.

Validation:
- `dotnet build app/App.fsproj` passed.
- Default-on warm YouTube run completed with no script error.
- `--chrome-render-jsruntime-test` passed: `377/377`, `/usr/bin/time elapsed=159.51`.

Next:
- Use remaining attribution/code-cache work for the next lever; parse-ahead does not address the remaining `20-21s` `script#36 exec` or `4-5s` lazy-compile cost.

### A5. RegExp construction/compile attribution in `script#36`

Status: investigated; cache implementation reverted. See D13.

Hypothesis:
- The remaining warm latency is still dominated by YouTube's main Kevlar bundle.
- Site-marker attribution points at `new RegExp(...)` in the main setup path strongly enough to justify direct regex-compile measurement before any more small runtime cleanup.

Evidence:
- Latest clean source baseline after the custom-element registry fix:
  - `script#36 compile=3866ms`, `exec=20270ms`, `total=24136ms`, `lazyCompile=4209ms`
  - `applyInlineScripts.done=39761ms`
  - `browse.renderFrameInitial=46351ms`
- Opt-in site-marker run is not end-to-end comparable because marker/snapshot overhead was large, but it split `script#36` into concrete sites:
  - `script#36 compile=3745ms`, `exec=22204ms`, `total=25950ms`, `lazyCompile=5382ms`
  - top concrete site: `ft=25350 site=10`, `VarDecl[x=Call(Construct,false,Var(RegExp),2)]`, `20 samples / 9.1%`
  - nearby broad setup site: `Object.keys(...).join(...)`, `17 samples / 7.7%`
- The matching body dump builds a large entity-style regex:
  - `Object.keys(b7s).sort(...)`
  - `Object.keys(WjS).sort(...)`
  - appends `;` / `;?`
  - `new RegExp("&(?:" + V.join("|") + "|#[xX][\\da-fA-F]+;?|#\\d+;?)", "g")`
- Direct `regex_compile` trace on a warm YouTube run:
  - `/usr/bin/time`: `elapsed=47.47`, `user=55.97`, `sys=2.83`, `maxrss=2195132`
  - `script#36 compile=3811ms`, `exec=20737ms`, `total=24549ms`, `lazyCompile=4099ms`
  - `applyInlineScripts.done=40581ms`
  - `browse.renderFrameInitial=47019ms`
  - `script#36` regex compiles: `count=1462`, `repeat=1092`, `unique=370`, `totalLen=48679`, `maxLen=18390`, `maxPipes=2126`, `maxBcLen=49848`, `failed=1`, `probes=1552`
  - top repeated `script#36` patterns:
    - `count=494 len=6 flags=1 pipes=0 hash=0x6F63845230A9F146`
    - `count=347 len=7 flags=1 pipes=0 hash=0xFFEBCA46E0C204FC`
    - `count=94 len=17 flags=0 pipes=0 hash=0xBBF9A1DDBD9E7A15`
    - `count=44 len=4 flags=0 pipes=0 hash=0xD943FFFE2858E7DC`

Read:
- The hot `join` site is probably setup for a regex constructor, not the fix target itself.
- The direct counters made a generic RegExp compiled-bytecode cache worth testing, but that experiment did not move YouTube latency enough to keep.
- Repeated same pattern/flags are common, but the repeats are mostly small and cheap in aggregate.
- One/few huge unique alternation patterns are present, but the cache result makes RegExp less likely to be the next seconds-scale lever unless a separate timing probe proves the huge unique compile dominates.

Next probe:
- Do not pursue more RegExp work without direct timing for the huge unique compile.
- Prefer page-script compile/lazy-compile/code-cache work or better attribution inside the remaining `script#36` top-level setup.

### A4. Lazy host-chain-backed ArrayBuffer / typed-array path

Status: committed as `b6faf7a Fix host-backed DataView reads`.

Hypothesis:
- Fetch response streams already arrive as immutable host buffer chains, and consumers often wrap/slice/append those chunks before mutating them.
- The current `chainBackedArrayBuffer` path defeats this by copying every byte into `__arrayBufferData` immediately.
- Keeping the host chain attached and materializing JS byte storage only on first destructive write, or when an operation truly needs mutable indexed storage, should reduce async stream latency and help the eventual media append path.

Evidence:
- Warm function-slot sampler after the WeakMap fix:
  - `/usr/bin/time elapsed=54.56`
  - `script#36 compile=3931ms`, `exec=23427ms`, `total=27359ms`
  - `applyInlineScripts.done=47524ms`
  - `browse.renderFrameInitial=54187ms`
- Stream-related async buckets:
  - `script#25.readyAsync` / `browser-ring-event` about `3.0s`
  - `script#27.readyAsync` about `1.7s`
  - top sampled body is the player stream pump, equivalent to `reader.read().then(onChunk, onError).then(...)`.
- Current implementation:
  - `chainBackedArrayBuffer` calls `hostChainByteArray`.
  - `hostChainByteArray` loops over the full chain with `HostBuffer.byteAt` and writes each byte into a JS array.
  - Host-chain metadata is still stored afterward, so the object is both copied and host-backed.

Correctness requirements:
- Numeric reads from `Uint8Array`/friends and `DataView` must read from host-chain storage when JS byte storage is not materialized.
- Numeric writes must materialize a mutable JS byte array before mutating.
- Existing host-chain metadata must keep working for `byteBodyChain`, `SourceBuffer.appendBuffer`, fetch clone/arrayBuffer, and outgoing network/body paths.

Zero-copy view-graph target:
- Treat all immutable byte movement as views over a buffer graph, not as flat copied JS byte arrays.
- Base nodes are immutable host buffer chains.
- `subarray` is a range/view over the same ArrayBuffer identity and must alias the original.
- `slice` creates a new ArrayBuffer identity, but can physically be a range over the immutable backing until that new buffer is mutated.
- Append/concat is a non-destructive node over existing chains/ranges; it should not flatten unless a consumer requires contiguous mutable bytes.
- Reads should resolve through the graph; writes, DataView setters, or indexed mutation should materialize only the affected ArrayBuffer.
- `SourceBuffer.appendBuffer` should preserve chains/ranges through the JS/DOM boundary; long term, the decoder/MSE side should accept chain segments directly instead of copying into an intermediate `DataBuffer`.

Implemented first pass:
- `chainBackedArrayBuffer` no longer eagerly fills `__arrayBufferData`.
- Typed-array indexed reads can read host-backed buffers.
- Typed-array indexed writes materialize/copy-on-write before mutation.
- Snapshot guard: generic no-op `browser_buffer_*` stubs are not installed over loaded browser QuoteLang extension placeholders; BrowserDomBridge patches those to real callbacks.

Implemented second pass:
- `new Uint8Array(hostBackedUint8Array)` now creates an independent host-buffer slice when the source typed array is the same constructor and the source buffer has not materialized.
- `TypedArray.prototype.slice` now creates an independent host-buffer slice for unmaterialized host-backed sources.
- Both paths fall back to the old element-copy behavior once `__arrayBufferData` is materialized, preserving copy semantics after indexed mutation.

Validation passed:
- `fetch-host-backed-uint8array`
  - now covers host-backed `new Uint8Array(chunk)` and `chunk.slice(...)`, plus source/copy mutation isolation.
- `fetch-host-chain-decode`
- `fetch-lazy-body`
- Full JS runtime suite from regenerated browser-extension snapshot: `377/377`, `elapsed=162.61`.

Negative YouTube result:
- Warm YouTube `--wait 0` timed out at 180s before reaching the main Kevlar `script#36`.
- Partial timing:
  - `script#25.run` about `3386ms`
  - `script#25.readyAsync` about `52310ms`
  - `script#26.readyAsync` about `50818ms`
  - `script#27.readyAsync` about `49729ms`
- Previous warm readyAsync buckets were low single-digit seconds.
- After the constructor/slice fast paths, warm YouTube still timed out at 180s:
  - `script#25.run` `3391ms`
  - `script#25.readyAsync` `53242ms`
  - `script#26.readyAsync` `50871ms`
  - `script#27.readyAsync` `48742ms`
  - no `script#36` before timeout
  - process CPU was saturated: `/usr/bin/time elapsed=180.32 user=181.97 sys=2.56`

Follow-up attribution:
- Host-buffer primitive counters during the 50s readyAsync drains were far too small to explain the wall:
  - after `script#25`: `length=188`, `u8=4188`, `slice=12`, `sliceBytes=163`, release/build calls in the low thousands
  - after `script#26`: `length=168`, `u8=2079`, `slice=12`, `sliceBytes=163`
- Tick splitting showed the wall is not sweep or the final microtask checkpoint:
  - `post-script#25-ready-async.sweep-async` about `2ms`
  - `post-script#25-ready-async.drain-browser-events` about `51107ms`
  - `post-script#25-ready-async.microtask-checkpoint` about `0ms`
- The long drain begins with one completed fetch waiting (`fetch=0/1/1/1`) and ends after new fetch work has been spawned (`fetch=4/0/5/1`).
- Per-event timing confirms this is individual fetch-completion dispatch, not broad ring-drain overhead:
  - `fetchId=1`, `type=96/FetchResponse`, payload `38`, elapsed `49592ms`
  - `fetchId=2`, `3`, `4`, and `6` take only `5-10ms`
  - `fetchId=5`, payload `38`, elapsed `50466ms`

JIT/body-dump attribution:
- `browser-ring-event` `func.Invoke` returned in about `3ms`, then draining 13 microtasks took about `69245ms`.
- 100% of samples during that drain were `ft=3679`, a YouTube uint32 parser helper:
  - `uM4=function(R,H){R.focus(H);return qn(R,H,4)?rr4(R).getUint32(H-R.Y):256*(256*(256*xo(R,H)+xo(R,H+1))+xo(R,H+2))+xo(R,H+3)}`
- The repeated hot names were `buffer`, `byteOffset`, `__arrayBufferData`, and `__typedArrayBytesPerElement`, with about 140k named gets and 23k numeric gets per 2s sample.
- The surrounding YouTube media scan advances with `b += T || 1`; if `DataView.getUint32` reads zero from lazy host-backed data, the scan degrades from media-box jumps to byte-by-byte scanning.

Updated likely cause:
- `TextDecoder.decode` already has a host-chain-aware `byteChain`, so the obvious decoder path is not the missing piece.
- Constructor, slice, typed-array `.set`, and generic fetch dispatch are no longer enough to explain the regression.
- The high-leverage bug is that DataView reads still assume materialized `__arrayBufferData`; lazy host-backed ArrayBuffers intentionally leave that slot `undefined`.
- `DataView.getUint32` also rereads `buffer`, `byteOffset`, and `__arrayBufferData` once per byte, which amplifies the parser path.
- Next fix `DataView.getUint32` and adjacent DataView reads to read host-backed ArrayBuffers directly, then remeasure the warm YouTube fetch-completion path.

Conclusion:
- Implemented host-backed `DataView.getUint32` over lazy ArrayBuffers and removed the per-byte metadata lookup inside that builtin.
- Focused tests passed:
  - `fetch-host-backed-uint8array`
  - `fetch-host-chain-decode`
  - `fetch-lazy-body`
- Warm YouTube result after the fix:
  - `script#25.readyAsync=1196ms`, with `FetchResponse fetchId=1 elapsed=1141ms`
  - `script#26.readyAsync=276ms`
  - `script#27.readyAsync=293ms`
  - `script#36 compile=4010ms`, `exec=22396ms`, `total=26407ms`
  - `applyInlineScripts.done=42307ms`
  - `browse.renderFrameInitial=48884ms`
- Staged-state validation without diagnostic bridge tracing:
  - `script#25.readyAsync=1187ms`
  - `script#26.readyAsync=289ms`
  - `script#27.readyAsync=284ms`
  - `script#36 compile=3932ms`, `exec=23003ms`, `total=26935ms`
  - `applyInlineScripts.done=42297ms`
  - `browse.renderFrameInitial=48443ms`
  - full JS runtime suite: `377/377`
- Before this fix, the bad lazy-host-chain runs spent about `49-53s` in each of the early readyAsync/fetch-completion buckets and often timed out before `script#36`.
- The next high-leverage target is back to `script#36` execution/lazy-compile attribution.

### A2. Opt-in headless wait-until-video-frame mode

Status: in progress, unvalidated.

Files touched:
- `platform/src/VideoDecode.fs`
- `engine/BrowserServices.fs`
- `app/src/BrowserApp.fs`

Hypothesis:
- The fixed `--wait 10000` costs iteration time after navigation.
- A generic opt-in wait can pump browser async work until any video session has a decoded frame, then render immediately.

Current implementation shape:
- Add `Platform.VideoDecode.hasDecodedFrame`.
- Expose it as `Browser.VideoService.hasDecodedFrame`.
- Add `--wait-video-frame MS` to headless browse.
- During the wait, call `Browser.VideoService.getFramebuffers()` so the predicate also ticks frame retrieval.

What happened so far:
- First YouTube attempt got stuck before reaching the new wait during script execution.
- Bounded retry reached the wait but failed because `decoder/vid-decoder/vid-decoder` had been removed during disk cleanup.
- Rebuilt the decoder with `decoder/vid-decoder/build.sh`.
- Decoder then started, but `--wait-video-frame 20000 --wait 0` timed out.
- Added framebuffer polling during the wait.
- Later retry hit the outer timeout before the new wait, so the flag is still not validated.

Current blocker:
- Live YouTube is not yet appending media bytes, so waiting for decoded frames cannot prove anything useful.

Validation target:
- Build passes.
- Warm YouTube with `--wait-video-frame 20000 --wait 0` reaches a decoder frame and renders it.
- Compare against fixed `--wait 10000` on `elapsed` and `browse.renderFrameInitial`.

The next live YouTube trace should start from the committed local MSE bridge baseline plus only the specific fix under test. Keep debug tracing temporary unless it becomes a generic diagnostic flag worth committing.

### A3. Find the media segment request trigger after source-buffer setup

Status: active investigation, no source fix yet.

Hypothesis:
- After `sourceopen` and source-buffer creation, YouTube should schedule player/network work that requests media segments and eventually calls `appendBuffer`.
- Since the current trace has source buffers but no `googlevideo`/`videoplayback` requests, the next blocking bug is probably in async scheduling, fetch/XHR flow, player state progression, or an exception after source-buffer setup.

Useful next probes:
- Run live YouTube with async-throw tracing enabled.
- Add temporary generic tracing around fetch/XHR open/send/complete for media URLs.
- Trace `SourceBuffer.appendBuffer` on returned source-buffer instances, but do not treat missing appends as the root cause until media URL fetches are understood.

Rejected shortcut:
- Do not special-case YouTube URLs or player code.

## Investigated, Kept As Fixes

### F6. Direct custom-element registry lookup/define path

Status: verified locally.

Files:
- `compiler/QuoteLang/BrowserDomRuntime.fs`

Hypothesis:
- Post-DataView JIT sampling put a large `script#36` share in Polymer/custom-element registration:
  - `ft1417` about `20.7%`, the custom-element registration wrapper ending in `customElements.define`.
  - `ft19091` about `25%`, a huge Kevlar top-level init body that includes registration/setup work.
- `customElementRegisteredName` linearly scanned all registered custom-element names on direct registry lookups/defines.
- YouTube/Polymer registers many custom elements, so a per-define/per-get name scan can become O(N^2) string equality work inside the sampled registration path.

Change:
- Use the definitions object directly by normalized custom-element name for `customElementCtorForName`, `customElementNameForCtor`, and `customElementRegistryDefine`.
- Remove the now-unused `customElementRegisteredName` linear scan helper.
- This is generic CustomElementRegistry behavior, not a YouTube-specific shortcut.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused custom-element surface test passed after the source cleanup and snapshot refresh:
  - `--dombridge-callback-surface-test custom-element-disable-template`
- Broader render/runtime suite passed before the final dead-code removal:
  - `--chrome-render-jsruntime-test`
  - `377/377 passed`
- Final cleaned warm YouTube run:
  - `script#25.readyAsync=1121ms`
  - `script#26.readyAsync=293ms`
  - `script#27.readyAsync=282ms`
  - `script#36 compile=3866ms`, `exec=20270ms`, `total=24136ms`, `lazyCompile=4209ms`
  - `applyInlineScripts.done=39761ms`
  - `browse.performNavigate=42210ms`
  - `browse.renderFrameInitial=46351ms`
  - `/usr/bin/time elapsed=46.76`

Comparison:
- Post-DataView staged warm baseline:
  - `script#36 exec=23003ms`
  - `applyInlineScripts.done=42297ms`
  - `browse.renderFrameInitial=48443ms`
- Confirming runs with the same source change before dead-code cleanup:
  - run 1: `script#36 exec=20523ms`, `applyInlineScripts.done=39877ms`, `renderFrameInitial=46069ms`, `elapsed=46.47`
  - run 2: `script#36 exec=20288ms`, `applyInlineScripts.done=39215ms`, `renderFrameInitial=45677ms`, `elapsed=46.17`

Read:
- This is a real multi-second steady-state win in the main YouTube JS path.
- It also gives a concrete explanation for the Polymer registration bucket that is not shape-count speculation: the registry itself was doing repeated linear name canonicalization while Polymer registered many elements.
- Remaining latency is still large; the next high-leverage work needs finer attribution inside `script#36` and lazy compile, especially the broad `ft19091` top-level setup bucket.

### F5. Add WeakMap object-key index for Polymer metadata caches

Status: verified locally.

Files:
- `compiler/QuoteLang/CollectionRuntime.fs`
- `compiler/QuoteLang/JsHeap.fs`
- `app/src/Sim/JsRuntimeTests.fs`

Hypothesis:
- YouTube `script#36` spends a large fraction of execution in Polymer/custom-element setup.
- Hot JIT samples concentrated in `ft24987 D`, `ft19092`, and `ft1418`.
- Dumped `ft24987 D` is a two-level metadata cache:
  - outer `H.get(l)` / `H.set(l, new h)`
  - inner `B.get(t)` / `B.set(t, new h)`
- `Map` already had a string-key index, but `WeakMap` object-key lookup was a linear scan over hidden key/value arrays. A global metadata WeakMap keyed by prototypes/classes can become quadratic during custom-element registration.

Change:
- Add hidden per-object WeakMap identity keys.
- Add a hidden null-prototype object index table on WeakMap instances after the collection crosses the same small threshold used by Map/Set string indexes.
- Keep the existing key/value arrays as storage and rebuild the index on delete when needed.

Validation:
- `dotnet build app/App.fsproj` passed.
- Standalone smoke returned `v95:false:y25:true`.
- Full JS runtime suite: `377/377 passed`, `/usr/bin/time elapsed=58.82`.
- First YouTube run after the source change paid a one-time browser runtime-extension save:
  - `installModernDomCore=64000ms`
  - `script#36 exec=22253ms`
  - not end-to-end comparable because of the snapshot write.
- True warm YouTube `--wait 0` after snapshot refresh:
  - `/usr/bin/time`: `elapsed=53.56`
  - `installModernDomCore=1303ms`
  - `script#36 compile=3937ms`, `exec=22730ms`, `total=26668ms`
  - `applyInlineScripts.done=46511ms`
  - `browse.performNavigate=49139ms`
  - `browse.renderFrameInitial=53202ms`

Comparison:
- Previous comparable warm baselines:
  - `youtube-dynmap-detail-warm`: `script#36 exec=33091ms`, `applyInlineScripts.done=56344ms`, `renderFrameInitial=63186ms`
  - `youtube-getflags-nomap-warm`: `script#36 exec=32699ms`, `applyInlineScripts.done=56109ms`, `renderFrameInitial=62649ms`
- WeakMap index warm:
  - `script#36 exec=22730ms`
  - `applyInlineScripts.done=46511ms`
  - `renderFrameInitial=53202ms`

Read:
- This is the first confirmed large steady-state YouTube JS execution win in this session.
- It also explains the Polymer/shape confusion: the hot work was not just shape creation count; it was runtime metadata lookup during custom-element/property registration.
- Remaining latency is still large enough for another high-leverage pass, but this fix moved about `9.5-10s` on the important path.

### F4. Batch browser QuoteLang runtime-extension snapshot saves

Status: verified locally.

Files:
- `app/src/BrowserDomBridge.fs`

Hypothesis:
- Stale snapshots and source-change runs were paying a large setup penalty because each newly compiled browser QuoteLang thunk saved the full runtime-extension snapshot immediately.
- The snapshot is roughly 383 MB, so repeated synchronous writes are a high-leverage iteration-loop and first-run-after-change problem.

Change:
- In `prepareAllBrowserQuoteLangRuntimeThunks`, record whether any thunk compiled during the loop.
- Recapture and save the runtime extension once after the loop instead of once per thunk plus once after the loop.

Validation:
- `dotnet build app/App.fsproj` passed.
- A stale-snapshot run after the source change compiled missing thunks and emitted only one `[snapshot] wrote QuoteLang runtime extension (13 thunks, 383042028 bytes)` line.
- A true warm run loaded the refreshed snapshot with no extension writes:
  - `/usr/bin/time`: `elapsed=77.21`
  - `applyInlineScripts.newWorld=1727ms`
  - `applyInlineScripts.installModernDomCore=1841ms`
  - `applyInlineScripts.done=67333ms`
  - `browse.performNavigate=69645ms`
  - `browse.renderFrameInitial=76771ms`

Read:
- This is a real high-leverage setup/iteration-loop fix.
- It does not reduce steady-state `script#36` execution; latest true warm run still had `script#36 total=41523ms`, `compile=4579ms`, `exec=36943ms`, `lazyCompile=5497ms`.

### F1. Skip no-map dyn-map helper calls on named property paths

Status: committed as `fd3f065`.

Files:
- `js/Runtime/Builtins.fs`

Hypothesis:
- `objGetShapeChain` must check own dynamic-map properties before prototype traversal so dynamic own props shadow prototype props.
- But when a tag-2 object has no dyn map, calling `objDynMapGet` cannot find anything and is avoidable overhead.

Change:
- On own shape miss, inspect the typed `JsObjectHeader` dyn-map slot for heap-tag-2 objects.
- If the dyn-map ref is zero or non-heap, skip `objDynMapGet` and continue to prototype traversal.
- Preserve the old helper path for tag 5 until its exact slot layout is verified.
- Apply the same guard to named-write cross-tier duplicate checking.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused dyn-map/prototype smoke returned `1,7,3,1,2,7,11,true,false`.
- Full JS runtime suite: `376/376 passed`.

Warm YouTube builtin-counter comparison, `--wait 0`:
- Before:
  - `/usr/bin/time`: `elapsed=65.08`
  - `scriptTotal=47792ms`
  - `totalApply=58139ms`
  - `browse.performNavigate=60743ms`
  - script #36 `dynGet calls=579466 withMap=351170 noMap=228296`
- After:
  - `/usr/bin/time`: `elapsed=62.40`
  - `scriptTotal=46680ms`
  - `totalApply=55925ms`
  - `browse.performNavigate=58108ms`
  - script #36 `dynGet calls=539788 withMap=351170 noMap=188618`

Read:
- Avoided `39678` no-map dyn-get helper calls in script #36.
- Improved `totalApply` by about `2214ms` in the builtin-counter run.
- Improved `browse.performNavigate` by about `2635ms` in the builtin-counter run.
- Normal fixed-wait end-to-end screenshot timing stayed effectively neutral because `--wait 10000` dominates the tail.

### F2. Restore GIF-backed local MSE append/decode coverage

Status: committed as `f536dc2`.

Files:
- `compiler/QuoteLang/BrowserDomRuntime.fs`
- `app/src/Sim/ChromeTests.fs`

Hypothesis:
- Local MSE bridge regressions are closer to the current YouTube playback failure than another blind JS-performance edit.
- If the bridge cannot pass its own source-buffer/append tests, live YouTube append/decode tracing is not trustworthy.

Change:
- Added `video/gif` to `mediaTypeSupportScore`.
- Updated two stale bridge lifecycle assertions so immediate `video.src` replacement no longer requires `old-open:open` for the detached old `MediaSource`.

Reference check:
- Chromium headless immediate replacement produced `new-open:open|old=closed|new=open`.
- This supports requiring live/new `sourceopen`, stale append suppression, and decode, but not requiring the old queued `sourceopen` to fire.

Validation:
- `dotnet build app/App.fsproj` passed.
- `--dombridge-callback-surface-test mse-media-bridge-regression` passed.

Read:
- This does not prove live YouTube playback by itself.
- It restores the focused local bridge suite so the next YouTube trace can be interpreted against a passing append/decode baseline.

### F3. Isolate DOM event-listener exceptions during dispatch

Status: committed source fix.

Files:
- `compiler/QuoteLang/BrowserDomRuntime.fs`
- `app/src/Sim/ChromeTests.fs`

Hypothesis:
- Browser event dispatch must isolate listener exceptions. A throwing listener should be reported but should not abort the rest of the dispatch/task.
- YouTube tries unsupported AV1 `addSourceBuffer` during `sourceopen`; if that exception aborts the host dispatch, later player work can be skipped.

Change:
- Dispatch `addEventListener` listeners through `JsHeap.call1Protected`.
- If a listener object has `handleEvent`, dispatch that through `call1Protected` with the listener object as `this`.
- Dispatch inline `on<event>` handlers through `call1Protected`.
- Current short-term behavior consumes the exception after `takeException`; browser-grade reporting to `window.onerror` can be a follow-up.

Validation:
- `dotnet build app/App.fsproj` passed.
- `--dombridge-callback-surface-test event-listener-exception-isolation` passed warm.
- `--dombridge-callback-surface-test mse-media-bridge-regression` passed.
- Live YouTube instance trace then showed `sourceopen` completion and WebM audio/video source buffers.

Read:
- This is a real generic correctness fix.
- It does not complete playback by itself: the latest trace still lacks media segment fetches/appends.

## Hypotheses Investigated And Discarded

### D18. One-pass `Object.keys` for ordinary objects removes the generated-regex setup cost

Status: discarded; source reverted.

Hypothesis:
- Post-`ef83f92` attribution still shows `Object.keys(...).join(...)` near the top of `script#36`.
- `obj_keys` currently scans shape properties once to count keys and again to fill the result array.
- For ordinary non-function objects, allocating `propCount + mapCount`, filling in one pass, and trimming length might remove enough work from YouTube's generated-regex setup to matter.

Evidence:
- Post-sync site-marker attribution:
  - instrumented run: `elapsed=44.77`, `applyInlineScripts.done=37119ms`, `browse.renderFrameInitial=44288ms`
  - `script#36 compile=1329ms`, `exec=20021ms`, `total=21351ms`, `lazyCompile=3136ms`
  - top concrete sites included `new RegExp(...)` at `10.1%`, `Object.keys(...).join(...)` at `8.9%`, and `Map.set` at `3.8%`.

Experiment:
- Added an ordinary-object fast path in `obj_keys`:
  - skip the count pass for non-function objects.
  - allocate an upper-bound array with `propCount + mapCount`.
  - fill eligible shape keys and dynamic-map keys once.
  - trim with `Arr.setLength`.
- Build passed.

Measurements:
- Warm run 1:
  - `/usr/bin/time elapsed=41.09`
  - `applyInlineScripts.done=33818ms`
  - `browse.renderFrameInitial=40678ms`
  - `script#36 compile=1412ms`, `exec=18237ms`, `total=19650ms`, `lazyCompile=1882ms`
- Warm run 2:
  - `/usr/bin/time elapsed=41.26`
  - `applyInlineScripts.done=33935ms`
  - `browse.renderFrameInitial=40783ms`
  - `script#36 compile=1284ms`, `exec=18369ms`, `total=19653ms`, `lazyCompile=1993ms`
- Committed incremental-sync baseline for comparison:
  - final warm `applyInlineScripts.done=33360ms`
  - `browse.renderFrameInitial=41827ms`
  - `script#36 total=19454ms`

Read:
- No clear win; script application and `script#36 total` were slightly worse.
- The first-render improvement is within page/load variance and not supported by the script-level timing.
- Do not chase `Object.keys` enumeration further without stronger timing proof.
- Source experiment was reverted and `dotnet build app/App.fsproj` passed afterward.

### D13. Generic RegExp compiled-bytecode cache removes a seconds-scale `script#36` cost

Status: investigated; source reverted.

Hypothesis:
- `script#36` compiled 1462 regexes, with 1092 repeated pattern/flag pairs.
- A generic cache of compiled RegExp bytecode could skip repeated `regex_compile` work while still allocating a fresh RegExp object per construction.

Change tested:
- Added a native bounded cache keyed by pattern code units plus parsed flags.
- Cache entries stored copied pattern code units and copied regex bytecode outside the JS heap.
- Cache hits allocated a fresh heap RegExp object and copied bytecode into it, preserving identity, `lastIndex`, source/flags, and expando behavior.

Validation:
- Build passed.
- Focused smoke passed repeated RegExp construction, object identity, independent `lastIndex`, source/flags, expandos, and repeated alternation matching.

Measurements:
- Pre-cache warm regex trace:
  - `script#36 compile=3811ms`, `exec=20737ms`, `total=24549ms`, `lazyCompile=4099ms`
  - `applyInlineScripts.done=40581ms`
  - `browse.renderFrameInitial=47019ms`
  - `regexCompile count=1462 repeat=1092 unique=370 maxLen=18390 maxPipes=2126 maxBcLen=49848 failed=1`
- Cache-enabled warm run after browser-extension snapshot was warm:
  - `/usr/bin/time elapsed=47.66`, `user=54.77`, `sys=2.74`, `maxrss=2198476`
  - `script#36 compile=3843ms`, `exec=21015ms`, `total=24859ms`, `lazyCompile=4308ms`
  - `applyInlineScripts.done=40165ms`
  - `browse.renderFrameInitial=47183ms`
  - `script#36 cache calls=1462 hit=1094 miss=368 insert=368 tableFull=0 arenaFull=0`
- Cache-disabled comparison on the same wrapper source:
  - `/usr/bin/time elapsed=48.57`, `user=56.33`, `sys=2.95`, `maxrss=2251788`
  - `script#36 compile=3910ms`, `exec=20881ms`, `total=24791ms`, `lazyCompile=4204ms`
  - `applyInlineScripts.done=41489ms`
  - `browse.renderFrameInitial=48107ms`

Read:
- The cache got real hits but did not reduce warm latency materially.
- Repeated regex compiles are not the next high-leverage fix.
- Reverted the cache implementation; keep only the attribution result.

### D12. `Array.prototype.join` fast path for dense string arrays fixes the hot regex setup site

Status: investigated; source reverted.

Hypothesis:
- Site-marker attribution showed a hot `Object.keys(...).join("|")` site feeding a large generated regex.
- A direct dense-string `Array.prototype.join` path might avoid enough temporary allocation/conversion to move `script#36`.

Change tested:
- Added a fast path to `method_arr_join` for dense arrays containing strings/nullish values after separator conversion.
- Kept generic behavior as fallback.

Validation:
- Build passed.
- Focused smoke matched current engine behavior.
- True warm YouTube after snapshot refresh:
  - `/usr/bin/time elapsed=46.87`
  - `script#36 compile=3896ms`, `exec=20361ms`, `total=24258ms`, `lazyCompile=4297ms`
  - `applyInlineScripts.done=39679ms`
  - `renderFrameInitial=46450ms`

Read:
- This is baseline/noise against the clean custom-element run (`script#36 exec=20270ms`, `renderFrameInitial=46351ms`).
- Reverted. The stronger lead is the following `new RegExp(...)` compile, not `join` itself.

### D11. Array.sort comparator calls are slow because each compare allocates a fresh args array

Status: investigated; source reverted.

Hypothesis:
- Post-WeakMap JIT samples showed `ft25349` spending about two seconds around:
  - `Object.keys(b7s).sort(UEL)`
  - `Object.keys(WjS).sort(UEL)`
  - `V.join("|")`
- The comparator is simple minified code: `UEL=function(q,D){return q<D?1:-1}`.
- `JsHeap.call2` currently lowers to `HL.JsNewArray [arg0; arg1]` plus generic `fn_apply`, so a sort comparator can allocate one transient array per comparison.

Change tested:
- In QuoteLang `Array.prototype.sort`, allocate one internal two-slot `compareArgs` array per sort and reuse it for comparator dispatch via `JsHeap.call`.

Validation:
- `dotnet build app/App.fsproj` passed.
- Full JS runtime suite passed: `377/377`, `/usr/bin/time elapsed=94.22`.

Warm YouTube result:
- First browser run after the source change paid a runtime-extension save and was ignored for end-to-end comparison.
- True warm run:
  - `/usr/bin/time`: `elapsed=53.52`
  - `script#36 compile=3860ms`, `exec=22688ms`, `total=26548ms`
  - `applyInlineScripts.done=46443ms`
  - `browse.performNavigate=48650ms`
  - `browse.renderFrameInitial=53137ms`
- Comparable post-WeakMap warm baseline:
  - `script#36 exec=22730ms`
  - `applyInlineScripts.done=46511ms`
  - `browse.renderFrameInitial=53202ms`

Conclusion:
- This is noise-level improvement, not a high-leverage fix.
- Avoiding comparator argument-array allocation alone does not explain the remaining warm latency.

### D10. Immediate customElements.define document queries are the next large wall

Status: investigated; source still has temporary diagnostics in `app/src/BrowserDomBridge.fs`.

Hypothesis:
- Post-WeakMap hot samples shifted toward Polymer/custom-element registration (`ft1418`, `ft19092`).
- Our `customElements.define` immediately calls `customElementUpgradeRootByName`, which runs `querySelectorAll` for the just-defined tag.
- If Polymer registers many elements before the DOM needs upgrading, one document query per definition could cost seconds.

Probe:
- Added env-gated host timing around `browser_dom_query_selector_all_count` and `browser_dom_query_selector_all_nth`.
- Ran live YouTube with `JS_TRACE_DOM_QUERY_TIMING=1`.

Result:
- The run paid a stale runtime snapshot setup and was not end-to-end comparable.
- The actual query totals were small:
  - `qsaCount calls=1168`
  - `qsaCount ms=99`
  - `qsaCount rows=1671`
  - `qsaNth calls=1671`
  - `qsaNth ms=5`
  - `selectors=1126`
- Hot custom-element tag selectors were effectively `0ms`.
- The same run's `script#36` stayed in the normal post-WeakMap range: `exec=22831ms`.

Conclusion:
- Immediate custom-element document queries are not the remaining high-leverage wall.
- The Polymer/custom-element hot time is inside JS/runtime registration work, not host DOM selector scans.

### D8. Hot `objDynMapLiveCount` helper calls are the main `script#36` wall

Status: investigated; not a high-leverage fix. Source currently still dirty as an experiment.

Hypothesis:
- `script#36` had `objDynMapLiveCount` around `237045` calls.
- Named-write and defineProperty paths only needed a boolean "does this object already have dynamic-map entries?", so direct dyn-map slot reads might remove a large helper-call bucket.

Change tested:
- Replaced hot `objDynMapLiveCount liveObjOff > 0L` checks in named-write/defineProperty paths with direct `JsObject` dyn-map slot reads and `JsDynMapHeader.Reserved0` live-count checks.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused `.tmp/current/dynmap-counter-smoke.js` returned `417`.

Warm YouTube result:
- `script#36 liveCount` dropped from `237045` to `6789`.
- `script#36 exec=32836ms`, versus counter-baseline `33091ms`.
- `applyInlineScripts.done=56192ms`, versus counter-baseline `56344ms`.
- `browse.performNavigate=58502ms`, versus counter-baseline `59185ms`.
- `browse.renderFrameInitial=62829ms`, versus counter-baseline `63186ms`.

Conclusion:
- This removed a large call count but did not materially move latency.
- Live-count helper calls are not the current high-leverage wall.

### D9. `objDynMapGetFlags` no-map nested lookup is the main `script#36` wall

Status: investigated; not a high-leverage fix. Source currently still dirty as an experiment.

Hypothesis:
- `script#36` had about `277979` dyn-map flag lookups and about `188626` dyn-map no-map gets.
- `objDynMapGetFlags` called `objDynMapGet` before proving a dyn map exists, so skipping the nested lookup on no-map objects might cut a meaningful chunk of runtime.

Change tested:
- Added a central no-map guard inside `objDynMapGetFlags`.
- If the receiver has no valid dyn-map ref, the helper clears `PropertyLookupFound` and returns `-1` without calling `objDynMapGet`.

Validation:
- `dotnet build app/App.fsproj` passed.
- Focused `.tmp/current/dynmap-counter-smoke.js` returned `417`.
- Smoke counters moved as intended: `dynGet` fell from `13` to `7`, `dynGetNoMap` to `0`.

Warm YouTube result:
- `script#36 dynGet calls` dropped from about `539839` to `414235`.
- `script#36 dynGet noMap` dropped from about `188626` to `63065`.
- `script#36 exec=32699ms`, versus counter-baseline `33091ms`.
- `applyInlineScripts.done=56109ms`, versus counter-baseline `56344ms`.
- `browse.performNavigate=58642ms`, versus counter-baseline `59185ms`.
- `browse.renderFrameInitial=62649ms`, versus counter-baseline `63186ms`.

Conclusion:
- This is a small generic cleanup at best, not the big latency lever.
- Large helper-count reductions in this path are not explaining the remaining roughly `33s` `script#36` execution.

### D6. DefineProperty data-descriptor fanout guard fixes YouTube shape churn

Status: discarded; source reverted.

Hypothesis:
- `Object.defineProperty` with runtime-looking data-descriptor names might bypass the existing shape/dynamic-map split and create many shape transitions.
- A per-parent fanout guard could route high-fanout descriptor-defined fields to the dynamic map with descriptor flags.

Validation:
- Focused smoke passed:
  - result `1780`
  - `shapeDelta=35`
  - `defineFlags=32`
  - `dynSet=8`
- Full JS runtime suite passed: `376/376 passed`.

YouTube result:
- Cold shape-profile pass: `script#36 shapes=+14446`, `transitions=+7630`, `shapeOrigins named=4220 propFlags=1867 defineFlags=3410`.
- Warm pass: `elapsed=64.30`, `script#36 total=37481ms`, `exec=33586ms`.

Conclusion:
- This did not materially reduce YouTube shape creation or improve latency.
- The defineProperty descriptor path is not the main source of the current `script#36` wall.

### D7. Name-fanout guard for ordinary named writes reduces latency

Status: discarded; source reverted.

Hypothesis:
- A name such as `superClass_` appearing on thousands of distinct parent shapes could be causing combinatorial shape growth.
- Once the same name is added to many distinct parent shapes, route later writes for that name to the dynamic map.

Validation:
- Focused smoke passed:
  - result `2415`
  - `named=65`
  - `dynSet=6`

YouTube result:
- Shape counts improved structurally:
  - `script#36 shapes=+10488`, down from about `+14502`.
  - `transitions=+3727`, down from about `+7680`.
  - `superClass_` capped at `64` shape transitions.
- Latency got much worse on true warm YouTube:
  - `elapsed=83.29`
  - `script#36 total=45046ms`
  - `exec=41059ms`
  - `applyInlineScripts.done=67500ms`
  - `browse.performNavigate=70206ms`
  - `browse.renderFrameInitial=82659ms`
- Dynamic-map traffic increased:
  - `dynGet` about `635725`
  - `dynSet` about `141053`
  - `icSlow` about `103365`

Conclusion:
- Shape count alone is not the latency lever.
- Moving hot field-like properties from shapes to the dynamic map is actively bad with the current dynamic-map/property access cost.
- The next promising direction is optimizing or precisely measuring the dynamic-map/property helper path, not adding broader demotion heuristics.

### D1. Warm setup is the steady-state YouTube bottleneck

Status: discarded, with a follow-up source fix kept as F4.

Experiment:
- Used `.tmp/current/setup-probe.html`, a tiny page with one inline script.
- Ran cold and warm with `BROWSER_TRACE_BROWSE_TIMING=1 --wait 0`.

Cold result after `.cache` deletion:
- `/usr/bin/time`: `elapsed=153.23`
- `applyInlineScripts.setup=151808ms`
- Large snapshot writes ended with a roughly 383 MB runtime snapshot.

Warm result:
- `/usr/bin/time`: `elapsed=2.61`
- Snapshot loaded.
- `[init] heap+jit=638ms builtins=0ms ic=15ms prelude=0ms total=653ms`
- `applyInlineScripts.setup=1290ms`

Conclusion:
- The scary setup number was cold snapshot/runtime-extension generation after cache deletion.
- Warm YouTube setup is around 1.3-1.8s once the snapshot is current, so setup is not the next steady-state page-latency lever.
- A related stale-snapshot source-change issue was real: repeated full snapshot saves during missing-thunk compilation. That was fixed in F4.

### D2. Fixed-wait screenshot alone proves decoded YouTube playback

Status: discarded as proof.

Reason:
- Recent fixed-wait screenshots show the YouTube player image/UI, but screenshots do not distinguish decoded video from poster/player UI.
- Current corrected media traces prove MSE attach, `play()`, and source-buffer creation.
- They still do not prove `appendBuffer`, `mse-append`, or a decoded frame during live YouTube.

Conclusion:
- Continue using screenshots as visual sanity checks, but require append/decode trace evidence for playback correctness.

### D3. `--wait-video-frame` can be validated before the append path works

Status: blocked/discarded for now.

Reason:
- The opt-in wait depends on an actual decoded frame.
- Current live YouTube trace does not show appended media bytes, so timeout is expected and not a useful performance result.

Conclusion:
- Resume A2 after A3 proves local and live append/decode progress.

### D4. Prototype-level MediaSource tracing proves `addSourceBuffer` is absent

Status: discarded.

Experiment:
- Added temporary tracing around MediaSource prototype methods while running live YouTube.
- The trace showed MSE create/attach/play but no `addSourceBuffer`.

Bug in the experiment:
- This DOM bridge installs MediaSource methods as own methods on each MediaSource instance.
- Prototype wrappers missed the real calls.

Corrected result:
- Instance-level tracing around the MediaSource object passed to `URL.createObjectURL` showed `sourceopen` dispatch and WebM audio/video `addSourceBuffer` calls.

Conclusion:
- Do not use prototype-only MediaSource tracing to infer missing player behavior in this runtime.

### D5. Broad timer budget pumping unlocks YouTube media fetches cheaply

Status: discarded as a near-term lever.

Experiment:
- Ran live YouTube with `BROWSER_WAIT_EVENT_LOOP_BUDGET_MS=50 --wait 10000`.
- Ran live YouTube with `BROWSER_WAIT_EVENT_LOOP_BUDGET_MS=5 --wait 5000`.

Results:
- 50 ms budget: no media URL fetch/appends; `browse.wait=161357ms`; elapsed about 169s.
- 5 ms budget: no media URL fetch/appends; `browse.wait=124155ms`; elapsed about 132s.

Conclusion:
- Broad page timer pumping makes the iteration loop much slower and did not unlock media append/decode.
- Prefer targeted async/fetch/player-state tracing over larger generic timer budgets.

## Candidate Backlog

### B1. Complete the live MSE/network path

Rationale:
- YouTube currently gets to MSE attach/play/source-buffer creation but not media URL fetch, append, or decode.
- Local bridge append/decode tests pass after `video/gif` support.

Risk:
- Sourceopen/sourceclose ordering and async exception behavior can affect page scripts. Validate with focused bridge tests and a live YouTube media trace.

### B2. Stop headless wait on first decoded frame

Rationale:
- Current fixed `--wait 10000` makes correctness iteration slower than necessary once decoded-frame detection works.

Dependency:
- Needs actual append/decode evidence first.

### B3. Direct/fast JS call path for narrow plain function calls

Rationale:
- Warm YouTube remains dominated by JS execution, especially Kevlar.

Constraints:
- Keep ordinary closure object semantics.
- Root eval stack before entering callee.
- Refresh runtime registers after return.
- Verify with GC/rooting smokes before YouTube.

### B4. Leaf helper profiling

Possible targets:
- `obj_get_by_name`
- `objDynMapGet`
- `obj_get_prop_flags`
- `B_arr_get_index`
- `B_to_string`
- `B_js_add_slow`
- `B_has_own_property_lookup`

Risk:
- Previous branchy micro-fast-paths reportedly regressed full YouTube timing, so each candidate needs a warm watch-page comparison.

## 2026-06-06 Dyn-Map Key Canonicalization

Status: fixed as a small generic cleanup; not the next big YouTube lever.

Change:
- On a successful `objDynMapGet` live-entry hit, if the stored bucket key is string-equal but not pointer-equal to the lookup string, rewrite the bucket key to the lookup string and record that canonical key as the last hit.
- This matches the existing own-dyn-map IC cache behavior and preserves JS semantics because object property keys are compared by string value, not string object identity.

Focused evidence:
- Reproducer: dynamic write with `String.fromCharCode(102, 111, 111)`, then repeated `Object.getOwnPropertyDescriptor(o, "foo")`.
- Before: `dynGet=20012`, `stringEq=20004`.
- After: `dynGet=20012`, `stringEq=3`.
- Warm loop stayed fast after refreshing the snapshot: `elapsed=1.48`.

YouTube evidence:
- Previous comparable hot-script run: `script#36 total=15074ms`, `exec=13753ms`, `stringEq=128770`, `navigate.done=30235ms`.
- After this fix: `script#36 total=15236ms`, `exec=13996ms`, `stringEq=128310`, `navigate.done=31291ms`.

Conclusion:
- This fixes a real pathological descriptor/dyn-map lookup case.
- It does not materially reduce current YouTube latency, so the next lever is still elsewhere in the `script#36` execution path.

## 2026-06-06 Shape Descriptor Hash Scan

Status: fixed as a generic descriptor/flags helper cleanup; not a material YouTube latency lever by itself.

Change:
- Removed backwards full string-compare fallbacks from shape descriptor scans in property flags / descriptor helpers.
- `Object.getOwnPropertyDescriptor` now hashes the lookup name and checks descriptor `NameHash` instead of comparing every descriptor name string on misses.
- This matches the rest of the runtime's shape lookup contract, where descriptor hashes are the primary property identity key.

Focused evidence:
- Reproducer: object literal with 30 fixed shape properties, then 200k missing `Object.getOwnPropertyDescriptor` calls.
- Before: warm `elapsed=5.33`.
- After: warm `elapsed=2.28`.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Descriptor/defineProperty smoke returned `2:true:true:true:2:false:false:false:true:2`, preserving existing flag behavior.
- `--dombridge-callback-surface-test fetch-stream-youtube-byte-queue` passed; warm browser snapshot loop returned to `elapsed=2.92`.

YouTube evidence:
- Previous comparable after dyn-map key canonicalization: `script#36 total=15236ms`, `exec=13996ms`, `navigate.done=31291ms`.
- After this fix: `script#36 total=15228ms`, `exec=14003ms`, `navigate.done=30863ms`.

Conclusion:
- Good focused cleanup, but current YouTube startup latency remains dominated by other `script#36` execution work.

## 2026-06-06 Descriptor No-Map Fallback Guard

Status: fixed as a generic descriptor/flags helper guard; focused win, not a material YouTube latency lever.

Change:
- `obj_get_prop_flags` now checks whether the object actually has a valid dynamic-map header before calling `objDynMapGetFlags` after a shape miss.
- `Object.getOwnPropertyDescriptor` now performs the same map-ref/tag guard before probing the dynamic map fallback.
- This keeps descriptor/flags misses on fixed-shape objects from doing a guaranteed-failing dynamic-map lookup.

Focused evidence:
- Reproducer: object literal with 30 fixed shape properties, then 200k missing `Object.getOwnPropertyDescriptor` calls.
- Before this guard, after the descriptor hash-scan fix: warm `elapsed=2.28`, with `dynGet=200007` and `dynGetNoMap=200000`.
- After: warm `elapsed=2.12`, with `dynGet=7`, `dynGetWithMap=7`, `dynGetNoMap=0`.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Descriptor/defineProperty smoke returned `2:true:true:true:2:false:false:false:true:2`.
- `--dombridge-callback-surface-test fetch-stream-youtube-byte-queue` passed; warm browser snapshot loop returned `elapsed=2.79`.

YouTube evidence:
- Previous comparable after descriptor hash scan: `script#36 total=15228ms`, `exec=14003ms`, `navigate.done=30863ms`, `flags get=277892`, `dynGet noMap=62790`.
- After this guard: `script#36 total=15190ms`, `exec=13826ms`, `navigate.done=30925ms`, `flags get=265430`, `dynGet noMap=62780`.

Conclusion:
- This removes a real local descriptor miss pathology.
- Current YouTube latency barely moves, so the next fix still needs to target a larger `script#36` execution bucket.

## 2026-06-06 Direct Function.prototype.call Adapter

Status: fixed as a generic call-path cleanup; not a material YouTube latency lever.

Change:
- Replaced the `Function.prototype.call` method adapter's intermediate args-array allocation with direct JsCall frame dispatch.
- The adapter now validates/forwards the target closure, decodes closure call metadata, uses `.call` user arg 0 as target `this`, and pushes the remaining user args directly from the current adapter frame.
- Non-callable targets keep the existing TypeError behavior.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Focused call smoke returned `3|42|7|true|T:1:2:3:4|ok:true|true`.
- `timeout 140s dotnet app/bin/Debug/net10.0/App.dll --jsruntime-test` passed `383/383`, elapsed `95.76s`.

YouTube evidence:
- First live run rebuilt the QuoteLang runtime extension snapshot, so it was not comparable.
- Warm comparable run: `.tmp/current/youtube-function-call-direct-warm2.*`, elapsed `33.74s`.
- `script#36 total=15249ms`, `exec=14000ms`, `applyInlineScripts.done=28163ms`, `navigate.done=30932ms`, `browse.renderFrameInitial=33272ms`.
- Best previous DOM tag cache warm run: `script#36 total=14678ms`, `exec=13311ms`, `applyInlineScripts.done=27151ms`, `navigate.done=30131ms`, `browse.renderFrameInitial=32519ms`.

Conclusion:
- This removes a real generic args-array round trip, but YouTube does not use `Function.prototype.call` enough for this narrow adapter to move the page.
- The hot script reported roughly 479 `.call` named accesses. A larger call-path lever would need to target ordinary BaselineV4 call lowering / `fn_apply` args-array creation for normal calls.

## 2026-06-06 Host-Backed TypedArray.set Append

Status: fixed as a generic zero-copy media-byte path improvement; not yet a live YouTube playback unlock.

Change:
- Extended `TypedArray.prototype.set` for same-constructor, same-element-width host-backed sources.
- The target ArrayBuffer can now adopt a host-chain slice on the first offset-0 write into a zero/materialized target, leaving unwritten tail bytes as implicit zeroes.
- Later writes at the current contiguous byte end append the existing target host chain and the new source slice using `browser_buffer_append`.
- Materializing a partial host-backed ArrayBuffer now allocates the public `byteLength`, filling bytes past current host length with zero.
- `DataView.getUint8` no longer treats host-chain tail bytes inside the view but beyond current host length as a bounds error.

Focused evidence:
- `fetch-host-backed-typedarray-set-compact` now covers the UMP-like shape:
  - `target = new Uint8Array(total)`
  - `target.set(chunk0, 0)`
  - read implicit zero tail
  - `target.set(chunk1, chunk0.length)`
  - later indexed mutation materializes without changing the source chunks.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- `--dombridge-callback-surface-test fetch-host-backed-typedarray-set-compact` passed cold and warm.
- Neighboring host-backed tests passed warm:
  - `fetch-host-backed-copy-on-write`
  - `fetch-host-backed-arraybuffer-slice-append`
  - `fetch-host-backed-dataview-reads`
- Full JS runtime suite passed `383/383`, elapsed `165.93s`.

YouTube evidence:
- Low-noise warm browse: elapsed `33.35s`.
- `script#36 total=14656ms`, `exec=13370ms`.
- `applyInlineScripts.done=27477ms`, `navigate.done=30443ms`, `browse.renderFrameInitial=32885ms`.
- Longer media wait with `--wait-video-frame 80000` timed out at the app level:
  - `browse.waitVideoFrame=109297ms`
  - `browse.renderFrameInitial=113345ms`
  - media trace reached MSE create/attach/play, but no `mse-append` and no decoded frame.

Conclusion:
- This completes the intended append/subarray/slice host-chain graph for the common contiguous typed-array compaction case.
- It does not move startup script latency, and the measured YouTube playback path still stops before SourceBuffer append. The next playback lever is upstream: media/player scheduling or media segment fetch progression.

## 2026-06-06 AV1 MSE Capability

Status: fixed as a generic media capability unlock; moves YouTube from SourceBuffer construction failure to actual MSE append, but not to first frame yet.

Cause:
- The post-zero-copy media-flow run still had no `SourceBuffer.appendBuffer`.
- The second YouTube playback cycle selected `video/mp4; codecs="av01.0.01M.08"`.
- Runtime capability logic blanket-rejected `av01`, so `MediaSource.addSourceBuffer` threw before any selected AV1 video segment could be appended.

Change:
- Removed the blanket `av01` invalid-shape rejection.
- Added `av01` to the supported `video/mp4` codec list.
- Existing malformed AV1 checks still reject strings such as `av01.0.99M.99`.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- `--dombridge-callback-surface-test mse-youtube-capabilities` passed, elapsed `2.80s`.

YouTube evidence:
- Post-fix run: `.tmp/current/youtube-av1-capability-rerun.*`, outer timeout `120.38s`.
- Capability path now reports AV1 as supported:
  - `MediaSource.isTypeSupported video/mp4; codecs=av01.0.05M.08 => true`
  - `MediaSource.isTypeSupported video/mp4; codecs="av01.0.12M.08"; width=3840; height=2160; framerate=25 => true`
- SourceBuffer construction now succeeds:
  - `mse.addSourceBuffer after mime=video/mp4; codecs="av01.0.01M.08"`
- Append now happens:
  - JS trace shows AV1 `sb.appendBuffer` for a 700-byte init segment and 113973-byte media chunks.
  - Native media bridge logs `mse-append mse=2` with totals `700`, `114673`, and `228646`.
  - Native media bridge also logs `mse-loadedmetadata` and `mse-canplay`.

Remaining blocker:
- No decoded frame yet.
- No `[browse-video-wait] hit`.
- No decoder frame markers in this run.
- Next investigation should start at the bridge between accumulated MSE bytes and `Platform.VideoDecode`: either decoder open is not being triggered for MSE appended bytes, the selected fragmented MP4/AV1 byte stream is not being fed in a decoder-compatible form, or the playback loop is not pumping the decoder after `canplay`.

## 2026-06-06 AV1 Decode With dav1d

Status: fixed as the first verified YouTube video playback path; AV1 MSE bytes now decode to frames.

Cause:
- After AV1 MSE support, the media bridge appended video bytes and `OPEN_STREAM` returned metadata.
- The static worker still used FFmpeg's native AV1 decoder.
- The native decoder emitted repeated `Get current frame error` messages and returned `decode-wait`; adding another 113973-byte media chunk still did not produce a frame.

Discarded experiment:
- Tried clearing custom AVIO EOF/error before every live-stream `av_read_frame`.
- Result was unchanged:
  - `open-stream` returned metadata,
  - native AV1 decode emitted the same frame errors,
  - the session returned `decode-wait`.
- That patch was removed before the retained fix.

Change:
- The decoder Containerfile now builds static dav1d before FFmpeg.
- FFmpeg is configured with `--enable-libdav1d` and `--enable-decoder=libdav1d`.
- The worker now prefers `avcodec_find_decoder_by_name("libdav1d")` for `AV_CODEC_ID_AV1`, falling back to the generic decoder lookup if unavailable.

Validation:
- `decoder/vid-decoder/build.sh` succeeded.
- `decoder/vid-decoder/vid-decoder` is statically linked and contains dav1d symbols.
- `--dombridge-callback-surface-test mse-decode-frame` passed with the rebuilt worker.

YouTube evidence:
- Trace: `.tmp/current/youtube-av1-dav1d.*`, elapsed `52.07s`.
- Native media/decode sequence:
  - `mse-append mse=2 ... bytes=700 total=700`
  - `mse-append mse=2 ... bytes=113973 total=114673`
  - `open-stream node=822 bytes=114673 done=false`
  - `metadata node=822 size=640x360 duration=213040000`
  - `frame node=822 slot=0 size=640x360 pts=0 frames=1`
  - later frames at `pts=40000`, `80000`, and `120000`
  - `[browse-video-wait] hit elapsed=6ms timeout=30000ms`
- Lower-noise timing: `.tmp/current/youtube-first-frame-dav1d-lowtrace.*`, elapsed `51.98s`.
- `script#36 total=14588ms`, `exec=13265ms`.
- `applyInlineScripts.done=35466ms`, `navigate.done=38414ms`.
- `[browse-video-wait] hit elapsed=5ms timeout=45000ms`.
- `browse.waitVideoFrame=38423ms`, `browse.renderFrameInitial=51514ms`.

Conclusion:
- YouTube video playback now reaches decoded frames.
- The remaining gap is latency: in the traced run, first frame availability is gated mainly by page/script startup before the media pipeline reaches append/decode.

## 2026-06-06 Host Chain Offset Append And Segment Index

Status: fixed as a generic zero-copy append/read performance bug; this is the largest YouTube latency win in the current JS/media path.

Cause:
- `TypedArray.prototype.set` had a stale `offset = 0` guard around the host-backed fast path.
- The later code already had bounds and contiguity checks for nonzero offsets, but it was unreachable.
- YouTube's UMP compaction shape repeatedly does `target.set(chunk, offset)` for contiguous chunk offsets, so most appends fell back through the slow materialized path.
- Removing the guard exposed the intended append graph but also made repeated appends create a deep host-chain tree; recursive byte/segment traversal could crash or make reads O(depth) per byte.

Change:
- Let same-type host-backed `TypedArray.set(source, offset)` enter the host-chain path for nonzero offsets.
- Kept the existing safety checks: target view starts at byte offset 0, write is in bounds, first write can adopt a source slice, later writes append only at the current contiguous host length.
- Added an iterative cached segment index for immutable host buffer chains.
- `immutableBufferChainByteAt`, `immutableBufferChainSegments`, and chain release no longer recursively walk deep append trees.
- The byte storage remains zero-copy: the cache stores `ArraySegment<byte>` views over retained immutable buffers.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Direct SharedMemory probe appended 20,000 one-byte chains, read first/middle/last bytes, flattened to 20,000 segments, read the full chain, and released it in `elapsed=1.71s`.
- Focused DOM tests passed:
  - `fetch-host-backed-typedarray-set-compact`
  - `fetch-host-backed-copy-on-write`
  - `fetch-host-backed-arraybuffer-slice-append`
  - `fetch-host-backed-dataview-reads`

YouTube evidence:
- Previous comparable low-noise run `.tmp/current/youtube-current-jit-summary-rerun.*`:
  - elapsed `58.99s`
  - `applyInlineScripts.done=53350ms`
  - `navigate.done=56063ms`
  - `browse.renderFrameInitial=58476ms`
  - `script#27.browserTasks elapsed=9823ms`, `ft=3676`
  - `script#28.readyAsync elapsed=9686ms`, `ft=3676`
- Post-fix warm run `.tmp/current/youtube-host-chain-index-warm.*`:
  - elapsed `30.65s`
  - `applyInlineScripts.done=25508ms`
  - `navigate.done=28610ms`
  - `browse.renderFrameInitial=30240ms`
  - `script#26.readyAsync elapsed=18ms`
  - `script#27` is now ordinary `spf.js`, `total=128ms`
  - `script#28 total=1ms`
  - no `ft=3676` multi-second drain bucket in the run

Conclusion:
- This removes about 28s from the low-noise initial-render path and eliminates the prior UMP chunk-compaction drain.
- Remaining latency is now mostly the normal large YouTube script path, especially `script#36` around 15.4s total, plus layout/render work.

## 2026-06-06 Typed-Array Metadata Hidden Slots

Status: fixed as a namespace hygiene bug with a modest startup improvement.

Cause:
- `ArrayBuffer` backing data is already stored in `JsHeap.HiddenSlot.arrayBufferData`; `__arrayBufferData` only appears in tests that assert it is not JS-visible.
- Typed arrays still used public metadata names:
  - `__typedArrayBytesPerElement`
  - `__typedArrayCtorName`
  - `__typedArrayToStringTag`
- That let ordinary objects spoof typed-array internals and added named-property traffic to a hot runtime surface.

Change:
- Added hidden slots for typed-array bytes-per-element, constructor name, and toString tag.
- Updated construction, indexed get/set, `subarray`, `slice`, `set`, and `Object.prototype.toString` branding to use hidden slots.
- Kept host-backed typed-array numeric reads correct by preventing the ordinary numeric miss fast path from bypassing typed-array fallback when hidden typed-array metadata is present.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Focused smoke passed:
  - fake public `__typedArrayBytesPerElement` remains an ordinary property,
  - real typed arrays do not expose the three `__typedArray*` names,
  - typed-array reads/writes, `subarray`, `slice`, copy construction, `set`, and branding still work.
- Full JS runtime suite passed `383/383`, elapsed `99.16s`.
- Focused DOM tests passed:
  - `fetch-host-backed-typedarray-set-compact`
  - `fetch-stream-youtube-byte-queue`
  - `fetch-host-backed-uint8array`
  - `fetch-arraybuffer-mse`

YouTube evidence:
- Current fresh pre-fix baseline `.tmp/current/youtube-current-fresh.*`:
  - `browse.waitVideoFrame=38223ms`
  - `browse.renderFrameInitial=40654ms`
- Post-fix warm run `.tmp/current/youtube-typedarray-hidden-metadata-fixed-warm.*`:
  - `browse.waitVideoFrame=36917ms`
  - `browse.renderFrameInitial=39341ms`
  - `script#36 total=14938ms`, `exec=13693ms`

Conclusion:
- This fixes the typed-array namespace leak and removes some public named-property work.
- The measured page-level win is modest, around 1.3s in this comparison; the next high-leverage work remains attribution and optimization inside the normal YouTube script startup path.

## 2026-06-06 TypedArray.set Constructor Name Value Compare

Status: fixed as a generic host-chain fast-path miss; restores the current YouTube media compaction path from byte-copy rebuild to host-chain slices/appends.

Cause:
- `TypedArray.prototype.set` compared hidden typed-array constructor-name metadata by raw heap-string identity.
- The constructor bootstrap already uses string-value comparison for this metadata, because the same constructor name can appear as distinct heap string objects.
- In the YouTube playback path, this made same-type `Uint8Array.set(source, offset)` miss the zero-copy host-chain path and fall back to indexed JS reads/writes.
- The fallback then rebuilt a host buffer from materialized bytes; the bad counter matched the media chunk size exactly: `builderByte=113973`.

Change:
- Added a local `stringEquals` helper to `js_typed_array_set`, matching the constructor bootstrap logic.
- Replaced the raw `targetCtorBits = sourceCtorBits` guard with value comparison.
- Existing safety checks remain in place: same element width, typed-array metadata present, target bounds, host-backed source, contiguous append/adopt rules, and copy-on-write materialization on mutation.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Focused DOM tests passed:
  - `fetch-host-backed-typedarray-set-compact`
  - `fetch-host-backed-dataview-reads`
  - `fetch-stream-youtube-byte-queue`
  - `fetch-arraybuffer-mse`

YouTube evidence:
- Before `.tmp/current/youtube-rebuilt-hostlength.*`:
  - elapsed `40.02s`
  - `script#26.readyAsync elapsed=6544ms`
  - `u8=115377`
  - `builderByte=113973`
  - `browse.waitVideoFrame=37190ms`
  - `browse.renderFrameInitial=39623ms`
- After `.tmp/current/youtube-typedarray-set-stringequals.*`:
  - elapsed `36.55s`
  - `script#26.readyAsync elapsed=302ms`
  - `u8=1378`
  - `builderByte=0`
  - `browse.waitVideoFrame=33654ms`
  - `browse.renderFrameInitial=36123ms`
- Screenshot `.tmp/current/youtube-typedarray-set-stringequals/browse-initial.png` shows a decoded YouTube frame rendered in the page.

Conclusion:
- This removes the current 113973-byte media materialization regression.
- The page still takes about 36s to first render in this dirty worktree, so the remaining high-leverage work is back in normal YouTube startup/script execution, not this media compaction copy.

## 2026-06-06 Current Script#36 Attribution And Discarded Direct-Call Attempt

Status: profiling update plus discarded experiment; no fix kept.

Current measurement:
- Run `.tmp/current/youtube-current-site-1ms.*`:
  - elapsed `36.40s`
  - setup `1640ms`
  - compile `6256ms`
  - exec `19915ms`
  - lazyCompile `4016ms`
  - scriptTotal `26197ms`
  - totalApply `31167ms`
  - `script#36 total=16576ms`, `exec=15223ms`, `lazyCompile=3096ms`
  - `browse.waitVideoFrame=33631ms`
  - `browse.renderFrameInitial=36008ms`
- Top `script#36` active-ft samples:
  - `ft19105` about `22.7%`
  - main/unknown `ft=-1` about `17.6%`
  - `ft1418` about `6.2%`
  - `ft25000` about `5.4%`
  - `ft20383` about `3.7%`
  - `ft45153` about `2.8%`
  - `ft25362` about `2.3%`
- `script#36` counters:
  - `get=131216`
  - `set=83702`
  - `computedSet=19577`
  - `icSlow=87682`
  - `dynGet=412730`
  - `dynSet=130974`
  - `defineProperty=150`
  - `defineProperties=380`
  - `regexCompile count=1462`, repeat `1094`, unique `368`

Checked lead:
- `ft25000` is a two-level collection cache helper.
- Current runtime already has WeakMap object indexes and Map/Set object indexes from earlier commits, so there was no missing generic object-key collection-index fix to apply.

Discarded experiment:
- Attempted a direct explicit-this call fast path in `compileCallFromStackWord`.
- Goal was to avoid building a transient args array and then immediately unpacking it in `fn_apply`.
- Build passed, but a small call smoke aborted with `Stack overflow`.
- Likely cause is JS call-frame ABI/root-frame mismatch: the existing direct `Function.prototype.call` adapter constructs a full RBP-anchored dynamic call frame, while the attempted threaded word fast path pushed a dynamic JS frame directly on the word stack.
- The experiment was removed; after rebuild the smoke exits normally again.

Conclusion:
- Ordinary call dispatch may still be a large lever, but a correct version should reuse the existing dynamic-call frame discipline instead of the removed word-stack shortcut.
- Next work should keep using current `script#36` attribution to find a lower-risk high-leverage path.

## 2026-06-06 Perf Map Attribution And Discarded hasOwnProperty.call Fast Path

Status: profiling update plus discarded experiment; no source fix kept.

Perf attribution:
- Latest native perf artifact `.tmp/current/youtube-perf-script36-native.*` was missing `JS_PERFMAP=1`, so it only showed raw JIT offsets.
- Older artifact `.tmp/current/youtube-perf-current-stringequals.*` did have `JS_PERFMAP=1` and `/tmp/perf-964098.map`.
- `perf report` did not apply the custom map automatically, but manual map lookup works:
  - `0x738644d00d7a` -> `B_obj_get_by_name +0x2e5`
  - `0x738645578122` -> `B_obj_set_prop +0x2e5`
  - `0x738644a09b73` -> `B_objDynMapGet +0x7d`
- Aggregating `memfd:jit` samples through that map put the leading named helpers at roughly:
  - `B_has_own_property_lookup` `5.13%` self
  - `B_objDynMapGet` `1.90%`
  - `B_objDictInsert` `1.63%`
  - `B_objGetShapeChain` `1.32%`
  - `B_obj_get_by_name` `1.32%`
  - `B_jsLessOrEqual` `1.15%`
  - `B_objSetNamedObjectPropProtoSetter` `1.14%`
  - `B_regexVmRun` `1.13%`
  - `B_objDynMapEntryAt` `1.01%`
  - `B_obj_set_prop` `0.89%`
- `memfd:doublemapper` remains .NET managed JIT code and is still not symbolicated. If we enable `DOTNET_PerfMapEnabled=1` together with `JS_PERFMAP=1`, the current JS perf-map writer may need merge support because both want `/tmp/perf-<pid>.map`.

Discarded experiment:
- Tried a guarded fast path inside the existing `Function.prototype.call` adapter for the common generic pattern `Object.prototype.hasOwnProperty.call(obj, key)`.
- The guard compared the decoded target function code pointer against the built-in `Object.prototype.hasOwnProperty` adapter, so replacement of either `hasOwnProperty` or `.call` should fall back to normal dispatch.
- During review, caught and fixed an experiment bug where the recorded code pointer was initially attached to the generic 3-arg method adapter instead of the actual hasOwnProperty adapter.
- Focused smoke passed with observable fallback behavior:
  - `true|false|false|replaced:a:1|callreplaced:a|true`
- First YouTube run `.tmp/current/youtube-hasown-call-fastpath.*` was polluted by a QuoteLang runtime-extension rebuild:
  - `applyInlineScripts.installModernDomCore=63425ms`
  - wrote `QuoteLang runtime extension (13 thunks, 384923882 bytes)`
  - not comparable for page latency.
- Warm run `.tmp/current/youtube-hasown-call-fastpath-warm.*`:
  - elapsed `36.66s`
  - `script#36 total=16529ms`, `exec=15256ms`
  - `applyInlineScripts.done=30889ms`
  - `navigate.done=33796ms`
  - `browse.waitVideoFrame=33810ms`
  - `browse.renderFrameInitial=36236ms`
- Baseline `.tmp/current/youtube-current-site-1ms.*`:
  - elapsed `36.40s`
  - `script#36 total=16576ms`, `exec=15223ms`
  - `applyInlineScripts.done=31167ms`
  - `navigate.done` around `33600ms`
  - `browse.waitVideoFrame=33631ms`
  - `browse.renderFrameInitial=36008ms`

Conclusion:
- The fast path is semantically plausible but does not improve first-frame latency or script#36 exec in the current YouTube flow.
- Reverted the experiment. Do not re-chase `Object.prototype.hasOwnProperty.call` as a narrow adapter fast path without new evidence that this exact call shape is a seconds-scale cost.
- The next lever should come from the top concrete script#36 active positions or from native/managed attribution, not another helper-level guess based only on sample counts.

## 2026-06-07 Discarded Map-Backed Named-Write Route

Status: discarded experiment; no source fix kept.

Hypothesis:
- The 5ms site sampler showed hot `ft19102` intervals doing sequential named writes into a wide namespace-like object.
- Existing `objSetNamedObjectPropNewShape` routes new named fields to the dynamic map once an object already has live dynamic-map entries, but `objSetNamedObjectPropCachedChild` runs before that fallback.
- Experiment: in `obj_set_prop`, when a named write misses own shape and the object already has a dynamic map, route a dyn-map miss through `objSetComputedKey` instead of `objSetNamedObjectProp`. This preserves the semantic front half and then inserts new data into the dynamic map, skipping cached-child shape transitions for already map-backed objects.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Focused smoke `.tmp/current/wide-dyn-named-smoke.js` returned:
  - `1|false|1|1|5|true|6|7|0|true|set:2,own:9`
- Existing smokes still passed:
  - `.tmp/current/dynmap-proto-smoke.js` -> `1,7,3,1,2,7,11,true,false`
  - `.tmp/current/descriptor-shape-semantics-smoke.js` -> `2:true:true:true:2:false:false:false:true:2`

YouTube result:
- First run `.tmp/current/youtube-wide-dyn-named-warm.*` was setup-polluted:
  - elapsed `94.83s`
  - `applyInlineScripts.installModernDomCore=63046ms`
  - wrote `QuoteLang runtime extension (13 thunks, 384973959 bytes)`
- Warm comparison `.tmp/current/youtube-wide-dyn-named-warm2.*`:
  - elapsed `33.96s`
  - `script#36 compile=1398ms`, `exec=13829ms`, `total=15227ms`
  - `script#36 shapes=+14329`, `transitions=+7590`
  - `applyInlineScripts.done=28158ms`
  - `navigate.done=31096ms`
  - `browse.waitVideoFrame=31107ms`
  - `browse.renderFrameInitial=33560ms`
- Previous warm baseline `.tmp/current/youtube-dynmap-set-canonical-warm2.*`:
  - elapsed `33.85s`
  - `script#36 total=15189ms`, `exec=13909ms`
  - `script#36 shapes=+14329`, `transitions=+7590`
  - `applyInlineScripts.done=28368ms`
  - `browse.renderFrameInitial=33373ms`

Conclusion:
- The route is semantically plausible, but it does not change shape creation/transition counts and does not improve first-frame latency.
- Reverted the experiment. The hot named writes are not explained by cached-child shape transitions on already map-backed objects.

## 2026-06-07 Discarded Deferred-Body-Off Knob

Status: discarded runtime knob; no source change.

Hypothesis:
- Warm YouTube still spends `~2.3s` in BaselineV4 lazy compilation.
- If lazy callback overhead is worse than compiling executed functions in the main compile phase, disabling deferred function bodies might reduce total page latency despite increasing initial compile time.

Experiment:
- Ran YouTube with `JS_BASELINE_V4_DEFER_BODIES=0` plus normal browse/script metrics:
  - artifact prefix `.tmp/current/youtube-defer-off-warm.*`

Result:
- The run was manually terminated after roughly 150s.
- It had only reached `script#23` (`player_es6...base.js`, `len=2480425`) and was eagerly compiling nested functions:
  - trace showed `deferBodies=false`
  - `linearity-func '<b4-fn-2>$1' linearized in 441ms`
- It had not reached the main Kevlar bundle.

Conclusion:
- Eagerly compiling all function bodies is a clear loss for YouTube and for the iteration loop.
- Keep deferral. The viable target is overhead/codegen for the actually executed lazy functions, not disabling lazy compilation globally.

## 2026-06-07 Discarded BaselineV4 Function CodeBuffer Sizing

Status: discarded experiment; source reverted.

Observation:
- Lazy trace `.tmp/current/youtube-lazy-trace-current.*` showed nearly all lazy compile time coming from one huge function:
  - `ftIdx=19105 name=<b4-lazy-1> elapsed=1624ms childStubs=25254 shapes=+1649`
  - total lazy trace summary: `count=4909 sumMs=1817 ge10=3 ge25=1 ge50=1 ge100=1`
- This matches the giant immediately executed wrapper body; previous eager `.call`/`.apply` IIFE work only moved this cost into initial compile.

Hypothesis:
- `compileFunctionBodyIntoSlot` starts every function body with `CodeBuffer(1024)`.
- Huge generated functions may pay repeated buffer growth/copy cost while emitting code.

Experiment:
- Temporarily sized the function `CodeBuffer` from body length, parameter count, and child-function count, capped at 4MB.
- `dotnet build app/App.fsproj --no-restore` passed.

Result:
- YouTube lazy trace `.tmp/current/youtube-codebuffer-sizing-lazy.*` regressed badly:
  - elapsed `83.92s`
  - `script#23 total=8096ms` vs usual `~3.9s`
  - `script#36 compile=2672ms`, `exec=33857ms`, `total=36529ms`
  - `script#36 lazyCompile=4743ms`
  - total lazy trace summary: `count=4911 sumMs=5309 ge10=14 ge25=4 ge50=1 ge100=1`
  - top lazy compile worsened to `ftIdx=19106 name=<b4-lazy-1> elapsed=4232ms childStubs=25254`
- Reverted and rebuilt successfully.

Conclusion:
- Naive over-allocation for huge function emit buffers is worse, likely due memory/GC/cache effects.
- Do not re-try body-size-based buffer preallocation without direct buffer-growth instrumentation proving copy growth dominates.

## 2026-06-07 Discarded Lazy-Stub Batch CodeBuffer Sizing

Status: discarded experiment; source reverted.

Hypothesis:
- The dominant lazy compile installs `25254` child stubs.
- `compileBaselineV4LazyStubs` knows the entry count but starts from a default `CodeBuffer()`, so repeated growth while emitting the stub table might contribute to the `~1.6s` lazy compile.

Experiment:
- Temporarily changed the lazy-stub batch buffer to:
  - `CodeBuffer(max 256 (entries.Length * 12 + 128))`
- Build passed.

Result:
- YouTube lazy trace `.tmp/current/youtube-lazystub-buffer-lazy.*` was a negative signal:
  - elapsed `82.39s`
  - `script#36 compile=2499ms`, `exec=34090ms`, `total=36589ms`
  - `script#36 lazyCompile=4160ms`
  - top lazy compile: `ftIdx=19106 name=<b4-lazy-1> elapsed=3544ms childStubs=25254`
  - total lazy trace summary: `count=4934 sumMs=4645 ge10=6 ge25=3 ge50=2 ge100=1`
- The run also showed inflated initial shape counts compared with the normal warm trace, so not every field is cleanly attributable to this one-line change. Still, there is no positive signal.
- Reverted and rebuilt successfully.

Conclusion:
- Lazy-stub `CodeBuffer` growth is not a proven win and the measured result regressed.
- Do not keep or re-try stub-buffer pre-sizing without a direct breakdown showing `installLazyStubsImpl` itself dominates.

## 2026-06-07 Discarded Function-Local Var No-Op Skip

Status: discarded experiment; source reverted.

Hypothesis:
- The huge immediately executed wrapper has many `var` declarations without initializers.
- Inside functions these bindings are already handled by the function prologue, but the statement emitter still called the top-level/global declaration helper for local `var` declarations before emitting nothing.
- Skipping that helper for function-local no-initializer `var` declarations might reduce the dominant lazy body compile.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed with the experiment.
- Focused smoke `.tmp/current/local-var-decl-noop-smoke.js` returned:
  - `undefined|true|undefined:false|number:7|3`
- Descriptor smoke still passed.

YouTube result:
- With temporary lazy-detail instrumentation still present:
  - `.tmp/current/youtube-local-var-noop-lazy.*`
  - elapsed `33.27s`
  - `script#36 compile=1394ms`, `exec=14037ms`, `total=15432ms`, `lazyCompile=1835ms`
  - top lazy detail: `ftIdx=19105 compile=1596ms shapeSync=20ms installStubs=13ms post=0ms total=1630ms childStubs=25254`
- Clean warm run with the var-skip experiment but without lazy-detail instrumentation:
  - `.tmp/current/youtube-local-var-noop-warm.*`
  - elapsed `34.08s`
  - `script#36 compile=1225ms`, `exec=14014ms`, `total=15240ms`, `lazyCompile=1932ms`
  - summary `setup=1557ms compile=5376ms exec=18359ms lazyCompile=2463ms totalApply=28251ms`
  - `browse.renderFrameInitial=33687ms`

Baseline comparison:
- Previous warm baseline `.tmp/current/youtube-dynmap-set-canonical-warm2.*`:
  - elapsed `33.85s`
  - `script#36 total=15189ms`, `exec=13909ms`
  - `summary totalApply=28368ms`
  - `browse.renderFrameInitial=33373ms`

Conclusion:
- No meaningful first-frame improvement; the warm result is slightly worse/noisy.
- The temporary lazy-detail split remains useful: on the giant lazy body, `shapeSync` was only `~20ms` and child-stub install only `~10-13ms`; the body emitter/codegen path itself is the expensive part.
- Reverted the source and rebuilt successfully in `.tmp/current/build-b4-local-var-revert.*`.

## 2026-06-07 Discarded Small RegExp Compile Cache

Status: discarded experiment; source reverted.

Hypothesis:
- Current `script#36` reports many repeated RegExp compilations:
  - `count=1462`, `repeat=1092`, `unique=370`
  - top repeated patterns include short `len=6 flags=1 count=494` and `len=7 flags=1 count=347`
- Caching compiled bytecode for exact small `(pattern, flags)` pairs could skip repeated parser/codegen work while still returning a fresh RegExp object.

Experiment:
- Added a bounded native cache for patterns up to `64` UTF-16 code units and bytecode up to `512` bytes.
- Cache hits copied cached bytecode into a fresh RegExp allocation and reset `lastIndex`; misses used the existing parser/emitter path.
- Hash collisions were guarded by exact pattern-character comparison.

Validation:
- `dotnet build app/App.fsproj --no-restore` passed.
- Focused smoke `.tmp/current/regex-small-cache-smoke.js` returned:
  - `true|true|0|0|true|2|0|0|true|0`
- This verified distinct RegExp objects, fresh `lastIndex`, no expando leakage, and repeated cached construction/match correctness.

YouTube result:
- Fresh reverted baseline `.tmp/current/youtube-current-after-reverts.*`:
  - elapsed `33.56s`
  - `script#36 compile=1401ms`, `exec=13954ms`, `total=15356ms`, `lazyCompile=1838ms`
  - summary `setup=1599ms compile=5634ms exec=18223ms lazyCompile=2312ms totalApply=28402ms`
  - `browse.renderFrameInitial=33137ms`
- First cache run `.tmp/current/youtube-regex-small-cache-warm.*` was polluted by runtime extension write:
  - elapsed `100.39s`
  - `applyInlineScripts.installModernDomCore=63943ms`
  - wrote `QuoteLang runtime extension (13 thunks, 385000774 bytes)`
  - `script#36 total=15212ms`, `exec=13885ms`
  - `browse.renderFrameInitial=99718ms`
- True warm cache run `.tmp/current/youtube-regex-small-cache-warm2.*`:
  - elapsed `34.39s`
  - `script#36 compile=1307ms`, `exec=14045ms`, `total=15352ms`, `lazyCompile=2015ms`
  - summary `setup=1843ms compile=5358ms exec=18280ms lazyCompile=2483ms totalApply=28351ms`
  - `browse.renderFrameInitial=33967ms`

Conclusion:
- No meaningful first-frame improvement; warm first render regressed by about `830ms`.
- `script#36 total` was essentially unchanged, with exec/lazy noise offsetting any compile change.
- Reverted the source and rebuilt successfully in `.tmp/current/build-regex-small-cache-revert.*`.
- Do not re-chase RegExp compile caching as a startup lever without direct wall-time evidence inside `regex_compile`; the repeated-count signal alone is not enough.

## 2026-06-07 ft19105 Call-Site Map Diagnostic

Status: diagnostic only; no source fix kept.

Context:
- After reverting the RegExp cache experiment, a small smoke refreshed the stale base runtime snapshot.
- The subsequent call-site-map YouTube run rebuilt the QuoteLang DOM runtime extension and had tracing overhead, so it is not a latency comparison.

Artifact:
- `.tmp/current/youtube-ft19105-callsite-map.*`
- elapsed `106.27s`
- `applyInlineScripts.installModernDomCore=63408ms`
- `script#36 lazyCompile=14198ms` with call-site tracing enabled.

Static call-site distribution for `ft=19105`:
- total call sites: `38747`
- by kind:
  - `method=36119`
  - `construct=1566`
  - `plain=1062`
- by argc:
  - `0=2577`
  - `1=10775`
  - `2=15656`
  - `3=485`
  - `4=9217`
  - `5=24`
  - `6=7`
  - `7=2`
  - `9=3`
  - `12=1`
- top kind/argc buckets:
  - `method/2=15048`
  - `method/4=9166`
  - `method/1=9140`
  - `method/0=2290`
  - `construct/1=962`
  - `plain/1=673`
  - `method/3=456`
  - `construct/2=444`

Conclusion:
- This is static source shape, not dynamic execution frequency.
- A no-this/plain direct-call fast path is unlikely to move the giant wrapper much by itself because the wrapper's call surface is overwhelmingly method calls.
- The next call-dispatch diagnostic should count dynamic call executions by kind/argc in a warm run.
- Any retained direct-call optimization should preserve the existing dynamic JS call-frame and root-frame discipline; the earlier word-stack shortcut failed this and overflowed.

## 2026-06-07 Warm Dynamic Call Counts

Status: diagnostic instrumentation only; no source fix retained from the count yet.

Instrumentation:
- Added opt-in BaselineV4 call counters behind `JS_BASELINE_V4_TRACE_CALL_COUNTS=1`.
- Aggregate counters are cheap enough for warm timing.
- Per-site counters add about `1s` overhead, so use them for attribution only.

Aggregate warm artifact:
- `.tmp/current/youtube-call-counts-warm.*`
- elapsed `33.55s`
- `script#36 compile=1333ms`, `exec=14026ms`, `total=15360ms`, `lazyCompile=1972ms`
- summary `totalApply=28363ms`
- `browse.waitVideoFrame=30686ms`
- `browse.renderFrameInitial=33139ms`

Top dynamic `script#36` call buckets:
- `plain/1=160046`
- `method/1=119259`
- `method/2=87135`
- `plain/3=49179`
- `method/0=28927`
- `plain/2=21340`
- `method/4=18824`
- `method/3=14106`
- `construct/0=10058`

Per-site warm artifact:
- `.tmp/current/youtube-callsite-counts-warm.*`
- elapsed `34.60s`
- `script#36 compile=1320ms`, `exec=14407ms`, `total=15728ms`, `lazyCompile=2104ms`
- `browse.renderFrameInitial=34201ms`

Top dynamic `script#36` sites:
- `24127`: `ft=25010 site=0 kind=plain argc=1 target=Var(String)`
- `19900`: `ft=25000 site=3 kind=method argc=1 target=Read(Var(B).get,false)`
- `19900`: `ft=25000 site=0 kind=method argc=1 target=Read(Var(H).get,false)`
- `14962`: `ft=20383 site=2 kind=method argc=0 target=Read(Var(D).next,false)`
- `12613`: `ft=25015 site=15 kind=plain argc=2 target=Sequence(2)`
- `11699`: `ft=22147 site=0 kind=plain argc=1 target=Var(Number)`
- `11628`: `ft=22246 site=0 kind=method argc=2 target=Read(Var(Reflect).metadata,false)`
- `11628`: `ft=45152 site=0 kind=plain argc=1 target=Var(e)`

Conclusion:
- The remaining hot path is broad, but the top dynamic sites are concrete.
- A plain-call-only shortcut is still too narrow for the wrapper overall.
- The next generic optimization attempt should be guarded global `String`/`Number` conversion or guarded method dispatch for hot builtins such as `Map`/`WeakMap.get`, measured against `.tmp/current/youtube-current-after-reverts.*`.

## 2026-06-07 Native Map/WeakMap.get Helper

Status: discarded; source reverted.

Attempt:
- Added QuoteLang markers for `JsHeap.collectionMapGet` and `JsHeap.collectionWeakMapGet`.
- Lowered those markers to standalone native builtins, `js_collection_map_get` and `js_collection_weakmap_get`.
- Replaced QuoteLang `mapGet` / `weakMapGet` bodies with calls into the native helpers.

Validation:
- Build passed before smoke testing.
- The minimal smoke `new Map().get("missing")` segfaulted with `JS_SNAPSHOT_AUTO=0`.
- GDB mapped the crash into `js_collection_map_get`, entry-relative `0x629`.
- The crash was a generated heap store through `rax=0xa000000137e8` with `heapBase=0x500000000590`, which looks like a double-added heap base.

Conclusion:
- The failure happens before any real collection lookup, in generated helper-internal allocation/closure code.
- The likely problem is the large standalone helper body with many nested local functions, not Map indexing semantics.
- Reverted all source changes from the experiment and rebuilt successfully in `.tmp/current/build-after-collection-get-revert.*`.
- Future collection work should avoid a large local-function-heavy native helper; prefer a smaller helper with straight-line loops or a method-call dispatch optimization that keeps the existing QuoteLang implementation.

## 2026-06-07 Combined JS/CoreCLR Perf Attribution

Status: diagnostic/instrumentation fix retained; no latency optimization yet.

Reason:
- Recent implementation attempts were too speculative relative to the remaining `~33-34s` first-frame latency.
- Switched back to attribution first: wall-time phase split, then sampled stacks with both generated-JS and managed .NET symbols.

Instrumentation fix:
- `dumpPerfMap` now preserves existing CoreCLR `/tmp/perf-<pid>.map` lines and rewrites only browser-owned `B_`/`BR_`/`JS_` symbols.
- This lets `DOTNET_PerfMapEnabled=1` and `JS_PERFMAP=1` work in the same run instead of one clobbering the other.
- Build passed in `.tmp/current/build-perfmap-merge.*`.

Warm combined artifact:
- `.tmp/current/youtube-perf-combined-symbols-warm.*`
- elapsed `34.08s`
- `applyInlineScripts.installModernDomCore=1507ms`
- `script#23 compile=3566ms`, `exec=646ms`, `total=4212ms`
- `script#36 compile=1301ms`, `exec=13790ms`, `total=15092ms`, `lazyCompile=1965ms`
- summary `setup=1526ms`, `compile=5730ms`, `exec=18056ms`, `lazyCompile=2525ms`, `totalApply=28205ms`
- `navigate.done=30537ms`
- `browse.waitVideoFrame=30549ms`
- `browse.renderFrameInitial=33161ms`

Raw leaf DSO split:
- `memfd:jit=30.07%`
- `libcoreclr=24.07%`
- `memfd:doublemapper=19.46%`
- `[unknown]/kernel=15.73%`
- `libclrjit=5.94%`

Top mapped leaf symbols:
- `B_has_own_property_lookup=4.65%`
- `B_objDynMapGet=1.64%`
- `B_objDictInsert=1.45%`
- `B_objGetShapeChain=1.28%`
- `B_obj_get_by_name=0.99%`
- `B_objDynMapEntryAt=0.92%`
- `B_regexVmRun=0.91%`
- `B_objSetNamedObjectPropProtoSetter=0.89%`
- `B_obj_set_prop=0.81%`

Grouped leaf buckets:
- property/shape/dyn-map helpers: `19.91%`
- managed parse/compile: `7.73%`
- browser/dom/render/media: `2.12%`
- conversion/string/op: `1.31%`
- array: `1.20%`
- regex: `1.01%`
- call/construct dispatch self: `0.11%`

Inclusive stack notes:
- `B_fn_apply=36.18%` and `B_js_construct_apply=9.47%` appear high inclusively, but their self time is low. They are ubiquitous call-stack frames, not automatic seconds-scale wins by themselves.
- Compile path is real: `compilePageScriptCore`/BaselineV4 around `10%` inclusive, parser around `6%`, lazy compile around `4.8%`.

Current read:
- The remaining latency is mostly JS startup: page scripts plus runtime property work.
- Media decode is not the startup blocker in this profile.
- No single helper is a smoking gun. The strongest runtime lead is the broad property/shape/dyn-map cluster.
- Compile is also material (`5.7s` compile plus `2.5s` lazy compile), so a script/code cache or parser/AST allocation reduction may be a larger lever than another one-off builtin fast path.

## 2026-06-07 Property Helper Source Attribution

Status: attribution attempt; initial `ytcfg` source read was downgraded after a filtered call-counter check.

Reason:
- The previous `property/shape/dyn-map helpers ~= 20%` bucket was too broad to justify another speculative helper rewrite.
- Resolved the current hot JS caller labels before choosing another fix.

Findings:
- Existing body dumps in `.tmp/current/yt-ft-current-perf/` resolve the main property-helper callers:
  - `ft=1036`: `ytcfg.d`, `return window.yt && yt.config_ || ytcfg.data_ || (ytcfg.data_ = {})`
  - `ft=1037`: `ytcfg.get(k,o)`, `return k in ytcfg.d() ? ytcfg.d()[k] : o`
  - `ft=1038`: `ytcfg.set(...)`, including `ytcfg.d()[key] = value` and object-copy `for-in` writes.
- Aggregated helper leaf callers from `.tmp/current/youtube-perf-combined-symbols-warm.property-callers.txt`:
  - property-helper leaf total in that file: `1882 / 11072` samples (`17.0%`).
  - `ytcfg.d` (`JS_b4_ft1036`): `1281` samples.
  - `ytcfg.set` (`JS_b4_ft1038`): `408` samples.
  - `ytcfg.get` (`JS_b4_ft1037`): `144` samples.
  - Combined `ytcfg.d/get/set`: `1833 / 1882`, or `97.4%` of attributed property-helper leaf samples.
- This is runtime execution of functions defined by the tiny early `script#1`, not time spent running `script#1` itself. Later large scripts repeatedly call those helpers.

Follow-up check:
- Added diagnostic-only dynamic call-counter report knobs:
  - `JS_BASELINE_V4_TRACE_CALL_COUNTS_TOP`
  - `JS_BASELINE_V4_TRACE_CALL_COUNTS_FILTER`
- Build passed: `.tmp/current/build-callcounter-filter.*`.
- Filtered run: `.tmp/current/youtube-ytcfg-callcounts.*`.
  - Not a latency baseline: the snapshot was stale, so setup fell back to slow init (`setup=99074ms`, elapsed `175.62s`).
  - Script execution still looked comparable: `script#36 total=14764ms`, `exec=13629ms`.
- Filtered dynamic call sites do not support high `ytcfg.get/set` activity in `script#36`:
  - `script#36` filtered sites for `ft=1036/1037/1038`: `<none>`.
  - Exact `ytcfg.d()` internal call sites appear only in early/small scripts, e.g. `script#11` has `84 + 2` filtered calls and later inline `ytcfg.set` snippets have tiny counts.
  - Static search of saved large bundles found no direct `ytcfg.d/get/set` calls outside inline setup snippets.
- Raw stack audit also showed suspicious generated-code range attribution around these ids:
  - `/tmp/perf-1540642.map` places `B_browser_rtc_dc_send` immediately before `JS_b4_ft1036`, inside the same generated page-code neighborhood.
  - Many helper samples have no reliable intermediate JS frame.

Revised read:
- The property/shape/dyn-map leaf bucket is real and still a strong runtime lead.
- The `ytcfg` source-owner claim is not proven and should not drive an optimization.
- The next rigorous step is source-site/function attribution for property helpers using current BaselineV4 site markers or explicit per-site counters, not post-hoc perf caller labels.
- Compile/code-cache remains the other measured seconds-scale lead: the same warm run had `compile=5730ms` and `lazyCompile=2525ms` page-wide.

## 2026-06-07 Fresh Site/Counter Attribution

Status: current measured baseline; no source change.

Command shape:
- `BROWSER_TRACE_BROWSE_TIMING=1`
- `BROWSER_TRACE_SCRIPT_METRICS=1`
- `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_EXEC=1`
- `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_INTERVAL_MS=5`
- `JS_BASELINE_V4_TRACE_SITE_MARKERS=1`
- `--browse https://www.youtube.com/watch?v=dQw4w9WgXcQ --wait-video-frame 45000 --wait 0`

Artifact:
- `.tmp/current/youtube-rigorous-site-current.*`
- Process time: `elapsed=36.08s`, `user=48.65s`, `sys=3.54s`, `maxrss=2286456`.

Wall-time breakdown:
- `installModernDomCore=1626ms`
- `script#23 compile=3690ms`, `exec=713ms`, `total=4403ms`
- `script#36 compile=1307ms`, `exec=15110ms`, `total=16418ms`, `lazyCompile=3074ms`
- Page summary: `setup=1647ms`, `compile=6023ms`, `exec=20118ms`, `lazyCompile=3995ms`, `totalApply=31050ms`
- `applyInlineScripts.done=31056ms`
- `navigate.done=33281ms`
- `browse.waitVideoFrame=33291ms`
- `browse.renderFrameInitial=35676ms`, including `renderFrame.contentReady=2097ms`

Main bundle aggregation:
- Parsed `2787` 5ms samples for `page-script/effects len=9807829`, covering `15106ms`.
- Counter totals over those samples:
  - `obj_get_by_name=131213`
  - `obj_set_prop=83691`
  - `obj_get_prop_flags=48095`
  - `ic_slow_get=86792`
  - `defineProperty=150`
  - `defineProperties=380`
  - `call=478`
  - `apply=405`
  - `length get/set=25768/285`

Top sampled wall buckets:
- `ft=-1 site=1 Expr Write(This.default_kevlar_base,true)`: `2749ms`, `18.2%`, almost zero property-counter deltas. This matches the `script#36 lazyCompile=3074ms` bucket.
- `ft=19105`: `3406ms`, `22.5%`, broad wrapper/top-level generated setup.
- `ft=1418`: `918ms`, `6.1%`, Polymer/custom-element style setup.
- `ft=25000`: `793ms`, `5.2%`, Map/iterator-style `get`/`set` loop sites.
- `ft=20383`: `548ms`, `3.6%`, iterator loop site.
- `ft=45153`: `519ms`, `3.4%`, Polymer properties/object setup.

Top individual property-counter sites:
- `ft=20383 site=4 If Sequence(2)`: `411ms`, `get=5519`, `set=2535`, `ic=3779`
- `ft=1418 site=11 Call(Method, Read(Var(m).call), 3)`: `369ms`, `get=4530`, `set=2949`, `ic=3215`
- `ft=25000 site=12 new h()`: `249ms`, `get=3088`, `set=1696`, `ic=2501`
- `ft=22245 site=15 Object.defineProperty-shaped expression`: `204ms`, `get=2986`, `set=975`, `ic=1918`

Read:
- The two solid current leads are compile/lazy compile and broad runtime property/setup work.
- The property work is real but diffuse; it does not currently justify another narrow helper guess.
- `defineProperty` is not a dominant counter in this run.
- The most direct seconds-scale latency lever is likely code-cache or faster lazy-compile/codegen for the wrapper path. Runtime work needs lower-overhead per-site helper timing or a demonstrably shared property-path fix across the Polymer/setup sites.

## 2026-06-07 Lazy/Wrapper Attribution Refinement

Status: stronger lead found from existing lazy-detail artifact; no source change.

Artifact:
- `.tmp/current/youtube-local-var-noop-lazy.stderr`

Lazy aggregate:
- `compiledEvents=4908`
- `totalElapsedMs=1799`
- `childStubs=27319`
- `shapes=2567`

Dominant body:
- `ftIdx=19105 name=<b4-lazy-1>`
- `elapsed=1630ms`
- `childStubs=25254`
- `shapes=+1649`
- Detailed split: `compile=1596ms`, `shapeSync=20ms`, `installStubs=13ms`, `post=0ms`

Stub install aggregate:
- `installEvents=874`
- `totalStubs=40984`
- `totalBytes=487626`
- Large volume, but not the wall-time driver for the dominant body.

Fresh-run cross-check:
- In `.tmp/current/youtube-rigorous-site-current.stderr`, the main bundle reports:
  - `ft=19105`: `631` active-function samples / `22.6%`
  - `ft=-1 site=1 Write(This.default_kevlar_base,true)`: `497` active-position samples / `17.8%`
- The `ft=-1` bucket has almost no property-counter deltas and matches the lazy/wrapper pause.
- The `ft=19105` samples are generated setup writes/assignments such as `Write(Var(_).name,true)` and `Assign(Var(...),Function(...))`, not a single helper call.

Read:
- The strongest current lead is the generated wrapper/lazy function path, not a narrow builtin/helper.
- Questions to answer before optimizing:
  - Why does the wrapper/root compile carry about `3.65M` nodes while producing tiny root code?
  - Why does lazy body `ft=19105` lower/compile a body with about `25k` child stubs on first execution?
  - Can that wrapper/lazy body be represented, cached, or compiled in a cheaper way without changing JS semantics?
- Runtime property work remains real, but it is currently the second target and needs either lower-overhead per-site timing or a shared generic property-path fix.

## 2026-06-07 Await Safepoint Analysis Gate

Status: source fix retained.

Problem:
- Focused player compile profiling showed `BaselineOsr.seedJsIrAwaitSites` / `JsIRFrameState.collectAwaitSites` taking about `2042ms`.
- `collectAwaitSites` walked and canonicalized every nested function body, even when that body had no direct `await` or `yield`.
- That made `deferBodies=true` much less effective: the machine-code body could be deferred while await/OSR metadata still analyzed many bodies that cannot produce await sites.

Source change:
- `js/Compile/JsIRFrameState.fs`
- Added a cheap JSIR direct safepoint scan for expressions/statements.
- `collectAwaitSites` and `collectFunctionFrameMetadataScopesForCps` now run the expensive canonical frame-state walk only when the script/function body directly contains `await` or `yield`.
- Nested functions are still traversed, so nested async/generator bodies are still discovered; bodies with no direct safepoint just contribute zero sites without canonical analysis.

Validation:
- Build passed: `.tmp/current/build-jsir-safepoint-gate.*`.
- Await OSR lazy tests passed: `.tmp/current/await-osr-lazy-after-safepoint-gate.*`.
- Await OSR scaffold tests passed: `.tmp/current/await-osr-scaffold-after-safepoint-gate.*`.

Focused player harness:
- Before: `.tmp/current/player-compile-node-profile.*`
  - `osrSeed=2041666us`
  - `compile-baseline-v4 lower=2476ms emit=1336ms total=3812ms`
- After: `.tmp/current/player-compile-node-profile-safepoint-gate.*` / `.tmp/current/player-compile-profile-safepoint-gate.*`
  - `osrSeed=449577-467055us`

Full YouTube comparison:
- Before: `.tmp/current/youtube-attribution-minperf.*`
  - `script#23 compile=3347ms`
  - `totalApply=28019ms`
  - `navigate.done=31102ms`
  - `browse.waitVideoFrame=31112ms`
  - `browse.renderFrameInitial=33584ms`
- After run 1: `.tmp/current/youtube-safepoint-gate.*`
  - `script#23 compile=1690ms`
  - `script#36 compile=1263ms exec=13801ms total=15064ms lazyCompile=2486ms`
  - `totalApply=25969ms`
  - `navigate.done=28187ms`
  - `browse.waitVideoFrame=28198ms`
  - `browse.renderFrameInitial=30741ms`
- After run 2: `.tmp/current/youtube-safepoint-gate-warm2.*`
  - `script#23 compile=1882ms`
  - `script#36 compile=1150ms exec=13619ms total=14769ms lazyCompile=2361ms`
  - `totalApply=25798ms`
  - `navigate.done=27994ms`
  - `browse.waitVideoFrame=28010ms`
  - `browse.renderFrameInitial=30530ms`

Read:
- Retained generic win: about `2s` less JS apply time and about `2.8-2.9s` less observed first-frame latency in these runs.
- Remaining dominant measured bucket is still script#36 execution/lazy work, not player compile.
- Next pass should attribute the `ft=19105` wrapper/lazy path and script#36 execution in more detail before trying another narrow helper optimization.

## 2026-06-07 Post-Safepoint Remaining Latency Attribution

Status: measurement pass only; no source fix from this section.

Artifacts:
- `.tmp/current/youtube-post-safepoint-lazy-trace.*`
- `.tmp/current/youtube-post-safepoint-site10.*`

Clean-ish lazy-trace timing:
- Process: `elapsed=31.49s`, `user=46.64s`, `sys=2.68s`, `maxrss=2452792`.
- `script#23`: `compile=1907ms`, `exec=665ms`, `total=2572ms`, `lazyCompile=54ms`.
- `script#36`: `compile=1271ms`, `exec=13430ms`, `total=14701ms`, `lazyCompile=1924ms`.
- Summary: `compile=3931ms`, `exec=17812ms`, `lazyCompile=2424ms`, `scriptTotal=21771ms`, `totalApply=26293ms`.
- First-frame path: `navigate.done=28683ms`, `browse.waitVideoFrame=28694ms`, `browse.renderFrameInitial=31116ms`.

Lazy distribution:
- Parsed `4912` lazy compile lines.
- Aggregate: `totalElapsedMs=1915`, `positiveElapsed=89`, `childStubs=27322`, `shapes=2567`.
- Dominant body: `ftIdx=19105 name=<b4-lazy-1> elapsed=1742ms childStubs=25254 shapes=+1649`.
- The lazy cost is therefore concentrated in one generated wrapper body, not spread evenly across thousands of callbacks.

Site/counter attribution:
- `.tmp/current/youtube-post-safepoint-site10.*` used `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_INTERVAL_MS=10` and `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_SUMMARY_ONLY=1`.
- The sampler is intrusive:
  - `elapsed=37.77s`
  - `script#36 exec=15292ms`, `lazyCompile=3108ms`
  - `totalApply=31836ms`
- Use this artifact for distribution only, not latency comparison.

Script#36 counters in the site run:
- `obj_get_by_name=131217`
- `obj_set_prop=83702`
- `obj_get_prop_flags=48095`
- `ic_slow_get=86809`
- `length get/set=25768/285`
- `prototype=16186`
- `call=479`, `apply=405`
- `defineProperty=150`, `defineProperties=380`
- `value=3794`

Top script#36 samples:
- `ft=19146` wrapper body: `331` samples, `22.0%`.
- `ft=-1 site=1 Write(This.default_kevlar_base,true)`: `266` samples, `17.7%`; this aligns with the lazy wrapper compile pause.
- `ft=25041 D`: `83` samples, `5.5%`, Map/iterator-style `get`/`set` loop.
- `ft=1418`: `76` samples, `5.1%`, Polymer/custom-element style callback/property setup.
- `ft=20424`: `59` samples, `3.9%`.
- `ft=45194`: `51` samples, `3.4%`, Polymer property/object setup.

Read:
- The remaining page latency now has two concrete buckets:
  - about `1.7-1.9s` in the lazy wrapper compile/register/stub path, dominated by one wrapper body with about `25k` child stubs;
  - about `11s+` of actual script#36 runtime after subtracting lazy compile, spread across wrapper setup, Map/iterator sites, Polymer/custom-element setup, and property helpers.
- Do not choose the next source change from raw helper counts alone.
- A next retained fix should either reduce the wrapper lazy child-function/stub work generically or target a property/call mechanism shared across the sampled runtime sites and then remeasure against the clean lazy-trace baseline.

## 2026-06-07 Prototype Setter Dyn-Map Guard

Status: source fix committed as `30b8ea5 Skip prototype dyn-map setter probes without flags`.

Why this was investigated:
- User concern: the latency work was becoming speculative.
- Fresh attribution was added for the four direct callers of `objDynMapGetFlags` before changing behavior.

Attribution before fix:
- Artifact: `.tmp/current/youtube-flags-attrib2.*`
- `script#36 dynMapDetails`:
  - `flags get=265276`
  - `byCaller protoSetter=175954`
  - `setFront=80178`
  - `objGetPropFlags=9144`
  - `descriptorRaw=0`
- Read: the large flag count was mostly named-property writes repeatedly walking prototypes to prove there was no inherited setter.

Fix:
- In `objSetNamedObjectPropProtoSetter`, check the prototype dyn-map header first.
- If the prototype map has no descriptor/flags side table, skip `objDynMapGetFlags`.
- This is generic and matches current semantics: this caller only acts on accessor setters, and this runtime represents dyn-map accessors through descriptor flags.

Verification:
- `dotnet build app/App.fsproj` succeeded.
- Focused smoke `.tmp/current/proto-dyn-setter-guard-smoke.js` returned `true:true`, covering:
  - data property on prototype dyn map still creates an own property on assignment;
  - dynamic-map inherited setter still fires.

Measured effect:
- Counter run after fix: `.tmp/current/youtube-protosetter-guard-builtin.*`
- `script#36`:
  - `flags get=99705` vs `265276` before
  - `protoSetter=10381` vs `175954` before
  - `dynGet calls=338898` vs `419735` before
  - `dynGet probes=376315` vs `486990` before
- Low-overhead run after snapshot warmup: `.tmp/current/youtube-protosetter-guard-fresh.*`
  - `elapsed=31.16s`
  - `totalApply=25451ms`
  - `applyInlineScripts.done=25464ms`
  - `navigate.done=28356ms`
  - `browse.waitVideoFrame=28366ms`
  - `browse.renderFrameInitial=30777ms`
  - `script#36 total=14509ms`

Read:
- This removed a lot of unnecessary generic property work, but it is not the big latency lever.
- Compared with `.tmp/current/youtube-rigorous-fresh.*`, `totalApply` only moved `25798ms -> 25451ms`, and `script#36 total` only moved `14547ms -> 14509ms`.
- Next step should be a fresh perf sample after `30b8ea5`; do not keep chasing dynamic-map flag micro-fixes unless the new profile still puts them near the top.

## 2026-06-07 Top-Down Attribution Refresh

Status: measurement only; no source changes in this pass.

Caveat:
- Current runnable worktree includes committed `14c2b8a` (the generic after-own-miss named-write helper) and older diagnostic dirty files. These numbers are current-worktree numbers, not a pristine `30b8ea5` checkout.

Artifacts:
- `.tmp/current/youtube-topdown-current1.*`
- `.tmp/current/youtube-topdown-current-builtin.*`
- `.tmp/current/youtube-topdown-current-perf-user.*`
- `.tmp/current/youtube-topdown-current-perf-user.mapped-dso.txt`

Fresh low-overhead timing:
- `elapsed=30.33s`
- `applyInlineScripts.done=25341ms`
- `navigate.done=27563ms`
- `browse.waitVideoFrame=27574ms`
- `browse.renderFrameInitial=29947ms`

Counter-enabled timing:
- `elapsed=31.83s`
- `totalApply=26526ms`
- Page summary: `setup=1922ms`, `compile=3806ms`, `exec=17948ms`, `lazyCompile=2417ms`, `scriptTotal=21778ms`.
- Top scripts:
  - `script#36`: `total=14978ms`, `exec=13657ms`, `compile=1321ms`, `lazyCompile=1952ms`.
  - `script#25`: `total=2814ms`, `exec=2813ms`, `lazyCompile=398ms`.
  - `script#23`: `total=2395ms`, `compile=1782ms`, `exec=613ms`.
- Top three scripts are `20187ms` of `21778ms` script total.

Current `script#36` counters:
- `get=131217`, `set=83702`, `computedSet=19577`, `flags=48095`, `icSlow=68050`.
- `dynGet probes=325456`, `dynSet probes=312414`, `dynMap stringEq=82223`.
- `hasOwn calls=0`.
- `objFlags shapeSteps=134193`.
- `setExisting calls=88569`, `scanSteps=84331`, `crossDyn probes=36620`.

User-space perf, DSO-aware first-mapped view:
- `js-builtin=38.32%`
- `native-coreclr=30.55%`
- `managed-runtime=9.63%`
- `managed-compile=9.60%`
- `native/other=6.10%`
- Buckets:
  - `property-runtime=26.41%`
  - `compile-managed=9.60%`
  - `other-js-builtin=8.83%`
  - `array-buffer-runtime=1.80%`
  - `regex-runtime=1.28%`

Read:
- JS apply is the wall-time gate: about `25-26.5s` before navigation can finish.
- `script#36` remains the largest single wall bucket at `14-15s`.
- Media/decode is not the current gate; video-frame wait is only about `9-12ms` after navigation.
- Property runtime is real but broad. It should be treated as a bucket, not as a single helper selected from a perf leaf.
- The large `native-coreclr` perf bucket is a symbolization/runtime/JIT bucket, not currently an actionable helper name. It needs better CoreCLR symbols or direct wall timers around BaselineV4/lazy/JIT transitions.
- Keep `B_has_own_property_lookup` discarded as a source-fix target unless direct counters change; direct counters still show `hasOwn calls=0`.

Next gate:
- Before another source edit, name the measured bucket expected to move and verify it after:
  - compile/lazy/JIT wall: `script#36` lazy wrapper compile, BaselineV4 lowering/analysis, or CoreCLR/JIT/native transition time; or
  - property runtime wall: `script#36 exec` plus direct counters such as `icSlow`, dyn-map probes/stringEq, named get/set/flags, or shape/flag scans.

## 2026-06-07 Snapshot Relocation Integrity Fix

Status: source fix staged for commit.

Why this was investigated:
- After `14c2b8a`, the current warm snapshot path crashed before any YouTube script executed.
- Crash artifact: `.tmp/current/youtube-post-14c2b8a-warm.*`
  - `exit=139`, `elapsed=4.16s`.
  - Last timing was `applyInlineScripts.newWorld=1402ms`.
- GDB/label-trace artifacts: `.tmp/current/youtube-snapshot-crash-gdb*.{stdout,stderr}` and `.tmp/current/youtube-snapshot-crash-label.*`.
  - Last entered JIT label before SIGSEGV was `quotelang-dom-install`.
  - `quotelang-timer-install` and `quotelang-promise-install` returned normally.

Cause:
- Snapshot relocation discovery scanned every 8-byte window of generated code and patched any value that looked like an address inside a saved JIT segment.
- The rebuilt snapshot is about `368M`, and `quotelang-dom-install` is a very large generated thunk, so false-positive relocation can corrupt instruction bytes.
- This is an iteration-loop correctness bug, not a YouTube JS latency bucket.

Fix:
- `js/Runtime/Snapshot.fs` now only relocates x64 `mov r64, imm64` immediates (`REX.W B8-BF`), which is the form this code generator uses for embedded absolute JIT addresses.
- Snapshot version bumped `11 -> 12` so the bad cache is ignored.

Verification:
- Build: `.tmp/current/build-snapshot-movabs-reloc.*`
  - `dotnet build app/App.fsproj --no-restore` passed, warnings only.
- Rebuild run: `.tmp/current/youtube-snapshot-movabs-rebuild.*`
  - Expected polluted setup because version `11` was rejected and the large DOM thunk was recompiled.
  - `exit=0`, `elapsed=120.30s`.
  - Wrote version-12 QuoteLang runtime extension.
- Warm verification: `.tmp/current/youtube-snapshot-movabs-warm.*`
  - `exit=0`, `elapsed=31.65s`.
  - Snapshot restored 13 thunks and `installModernDomCore=1786ms`.
  - `applyInlineScripts.done=25877ms`, `navigate.done=28791ms`, `browse.waitVideoFrame=28801ms`, `browse.renderFrameInitial=31202ms`.
  - `script#36 total=14469ms`, `exec=13155ms`, `lazyCompile=1981ms`.

Read:
- This restores the fast warm/live iteration loop. It does not materially reduce current YouTube first-frame latency; the measured gate remains JS apply, especially `script#36`.
- Next latency work should return to top-down attribution inside `script#36` execution/lazy compile or a directly measured shared property/call bucket.

## 2026-06-07 Rigorous Warm YouTube Latency Baseline

Purpose: reset from speculative optimization to top-down attribution. No source changes were made.

Artifacts:
- `.tmp/current/build-rigor-current.*`
- `.tmp/current/youtube-rigor-sourcecheck.*`
- `.tmp/current/youtube-rigor-warm-baseline.*`
- `.tmp/current/youtube-rigor-warm-perf.*`
- `.tmp/current/youtube-rigor-warm-perf.mapped-dso.txt`
- `.tmp/current/youtube-rigor-warm-perf.by-comm.txt`
- `.tmp/current/youtube-rigor-warm-perf.by-comm-bucket.txt`
- `.tmp/current/youtube-rigor-warm-counters.*`

Snapshot/setup:
- The first source-check run was not valid latency data because it rebuilt the stale snapshot: `Snapshot stale: source files changed since save (sha256 mismatch)`.
- That run took `elapsed=119.11s`, with `applyInlineScripts.installModernDomCore=90776ms`.

Clean warm baseline:
- `elapsed=31.25s`, `user=42.62s`, `sys=2.58s`, `maxrss=2323956`.
- Snapshot loaded cleanly and restored `13` QuoteLang thunks.
- `applyInlineScripts.newWorld=1323ms`, `installModernDomCore=1448ms`.
- `applyInlineScripts.done=25569ms`, `browse.waitVideoFrame=28411ms`, `browse.renderFrameInitial=30784ms`.
- Top scripts:
  - `script#36`: `total=14423ms`, `compile=1397ms`, `exec=13026ms`, `lazyCompile=1926ms`.
  - `script#25`: `total=2824ms`, `exec=2824ms`, `lazyCompile=513ms`.
  - `script#23`: `total=2453ms`, `compile=1866ms`, `exec=586ms`.

Perf sample:
- Comparable wall timing: `elapsed=31.80s`, `applyInlineScripts.done=26024ms`, `script#36 total=14566ms`.
- Captured `6022` samples.
- First mapped buckets:
  - `native-coreclr=30.89%`
  - `property-runtime=25.94%`
  - `native/other=22.16%` (partly unresolved JIT/native code; do not over-interpret)
  - `compile-managed=10.64%`
- Thread split:
  - `dotnet=65.93%`
  - `.NET Server GC=14.36%`
  - `.NET TP Worker=12.37%`
  - `.NET Tiered Com=4.44%`
  - `.NET BGC=2.47%`
- Cross-tab:
  - Main `dotnet` thread: `property-runtime=25.94%` of all sampled cycles and `39.34%` of main-thread cycles.
  - GC threads: `.NET Server GC + .NET BGC = 16.83%` of all sampled cycles.
  - TP worker: `compile-managed=6.11%` of all sampled cycles and `49.41%` of worker cycles.

Counter-enabled warm run:
- `elapsed=31.17s`, `applyInlineScripts.done=25897ms`, `renderFrameInitial=30680ms`.
- Page summary: `setup=1600ms`, `compile=3895ms`, `exec=17672ms`, `lazyCompile=2371ms`, `scriptTotal=21598ms`, `totalApply=25891ms`.
- `script#36`: `total=14862ms`, `exec=13586ms`, `lazyCompile=1923ms`.
- `script#36` direct counters:
  - ops: `get=131217`, `set=83702`, `computedSet=19577`, `flags=48095`, `icSlow=68050`.
  - dyn-map: `dynGet calls=307009 probes=325492`, `dynSet calls=130974 probes=312456`, `dynSet created=44603`.
  - details: `hash name=190796`, `hash string=53433`, `stringEq=82257`.
  - shapes/flags: `objFlags shapeSteps=134193`, `shapeMisses=21638`, `shapeOrigins named=4163 namedOverflow=5 propFlags=1791 defineFlags=3427`.
  - `hasOwn calls=0`, so raw `B_has_own_property_lookup` remains an unwind/symbolization artifact, not a literal next target.

Solid leads:
- JS apply is the wall gate: about `25.6-26.0s` of the `31s` first-frame path.
- `script#36` is the largest single wall gate: about `14.4-14.9s`.
- Main-thread property runtime is the strongest resolved CPU lead and is backed by direct counters.
- GC is also real: server/background GC threads consumed `16.83%` sampled cycles. We do not yet have pause/allocation attribution because `dotnet-trace` and `dotnet-counters` are not installed.
- Compile/lazy work remains seconds-scale: page `compile=3.9s`, `lazyCompile=2.37s`, and perf shows compile-managed work on TP workers.

Next non-speculative source work should target one measured bucket and define its expected movement before editing:
- property runtime: reduce main-thread `script#36` `icSlow`, dyn-map probes/string equality, or shape/flag steps; or
- allocation/GC: add lightweight in-process GC/allocation counters or inspect obvious allocation-heavy property/compile paths; or
- compile/lazy: split parser/lowering/lazy compile time enough to name a fix.

## 2026-06-07 Property Site-Cost Trace

Purpose: narrow the measured property-runtime lead without guessing at a helper. No source changes were made.

Artifact:
- `.tmp/current/youtube-rigor-sitecost.*`

Diagnostic env:
- `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_EXEC=1`
- `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_SUMMARY_ONLY=1`
- `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_INTERVAL_MS=50`
- `JS_BASELINE_V4_TRACE_SITE_MARKERS=1`

Caveats:
- This run perturbs timing.
- It fetched a `kevlar_base_cow_tracing` script variant, so use it for attribution shape, not exact latency comparison.

Timing:
- `elapsed=34.47s`.
- `applyInlineScripts.done=29243ms`, `renderFrameInitial=34003ms`.
- `script#36 len=9823602 total=16176ms`, `exec=14821ms`, `lazyCompile=3101ms`.

`script#36` top active samples:
- `ft=19124 <anonymous@ft19124> body=222`: `64` samples / `21.8%`.
- `ft=-1` top-level wrapper/default export: `54` samples / `18.4%`.
- `ft=20417`: `19` samples / `6.5%`.
- `ft=25075 D`: `19` samples / `6.5%`.

`script#36` top active property-cost functions:
- `ft=19124`: `propOps=76144`, `get=27148`, `set=23565`, `flags=10178`, `ic=15253`, `dynProbes=150206`, `samples=64`.
- `ft=20417`: `propOps=31955`, `dynProbes=56770`, `samples=19`.
- `ft=25075`: `propOps=31275`, `dynProbes=59320`, `samples=19`.
- `ft=45251`: `propOps=14660`, `dynProbes=24614`, `samples=9`.
- `ft=44834`: `propOps=12956`, `dynProbes=30809`, `samples=9`.

`script#36` top active property-cost sites:
- `ft=20417 site=4`: `If Sequence(2)`, `propOps=23244`, `dynProbes=42275`, `samples=14`.
- `ft=45281 site=2`: `Object.defineProperty(...)`, `propOps=11993`, `dynProbes=21213`, `samples=7`.
- `ft=25075 site=12`: `Assign(l, new h())`, `propOps=9665`, `dynProbes=20231`, `samples=6`.
- `ft=20417 site=3`: iterator `.next()`, `propOps=8711`, `dynProbes=14495`, `samples=5`.
- `ft=25075 site=13`: `B.set(...)`, `propOps=7891`, `dynProbes=15011`, `samples=5`.
- `ft=22292 site=15`: includes `Object.defineProperty(...)`, `propOps=7078`, `dynProbes=12372`, `samples=4`.

Read:
- The property cost is not one narrow named helper. It is spread through a small set of generic abstraction sites: iterator loops, `Map`/collection operations, constructor/helper calls, and `Object.defineProperty`.
- The current named-read/write ICs already have own-shape and own-dyn-map paths, but each site has only four entries. The trace is consistent with polymorphic churn, but we have not yet counted IC overflow/eviction, so changing capacity would still be speculative.
- Next rigorous step for the property lead: add or enable a direct IC-entry overflow/eviction counter, then only change IC capacity/policy if that counter is high and moves after the change.

## 2026-06-07 Method Named-Read Own Dyn-Map Probe

Artifacts:
- `.tmp/current/build-method-own-dyn-probe-debug.*`
- `.tmp/current/method-own-dyn-probe-smoke.*`
- `.tmp/current/youtube-method-own-dyn-probe-warm.*`
- `.tmp/current/youtube-method-own-dyn-probe-warm2.*`

Measured cause:
- IC saturation was not the main issue: previous `script#36` had only `ownData evict=175` and `ownDyn evict=0`.
- Plain named reads had the cold `ic_try_get_own_dynmap` probe; method named reads did not, so `o.m()` on dynamic-map methods went through full `ic_slow_get` on cold misses.

Fix:
- `compileMethodNamedReadICWord` now tries the own dynamic-map probe before full `ic_slow_get`, preserving the method-call stack shape.

Validation:
- Debug app build passed.
- Focused dynamically written method smoke returned `840`, with `icOwnDyn=0` and `ownDyn insert=0`.
- First YouTube run was a snapshot-extension refresh and not valid latency data: `installModernDomCore=55419ms`.
- Clean warm run:
  - `elapsed=31.25s`
  - `applyInlineScripts.done=25712ms`
  - `browse.waitVideoFrame=28384ms`
  - `browse.renderFrameInitial=30856ms`
  - `script#36 total=14769ms`, `exec=13450ms`, `lazyCompile=1850ms`
  - `script#36 icSlow 68050 -> 32330`
  - `script#36 ic ownDyn 35776 -> 56`
  - `script#36 ownDyn insert 35746 -> 26`

Read:
- Counter movement is strong, but wall-clock movement is only noise/modest. First-frame remains around `31s`.
- Run a fresh post-fix perf sample before more property work; the old `property-runtime=25.94%` bucket may have changed shape after this fix.

## 2026-06-07 Post-Fix Perf Sample

Artifact:
- `.tmp/current/youtube-method-own-dyn-probe-perf.*`
- `.tmp/current/youtube-method-own-dyn-probe-perf.mapped-dso.txt`

Timing:
- `applyInlineScripts.done=26081ms`
- `browse.waitVideoFrame=28519ms`
- `browse.renderFrameInitial=31097ms`
- `script#36 total=14750ms`, `exec=13404ms`, `lazyCompile=1949ms`

Perf buckets:
- `6147` samples.
- Leaf buckets:
  - `native/other=31.14%`
  - `native-coreclr=28.76%`
  - `property-runtime=23.29%`
  - `managed-app=7.66%`
  - `other-js-builtin=6.07%`
- Main `dotnet` thread:
  - `property-runtime=23.29%` of all samples / `36.09%` of main-thread samples.
  - Previous rigorous perf: `25.94%` of all samples / `39.34%` of main-thread samples.
- GC threads:
  - `.NET Server GC=11.58%`
  - `.NET BGC=3.77%`
  - combined `15.35%`, close to previous `16.83%`.

Read:
- The method own-dyn probe fix reduced direct IC slow counters but did not materially reduce first-frame latency.
- Next work should not be another own-dyn IC policy tweak. Stronger measured leads are allocation/GC attribution, unresolved native/managed execution attribution, and compile/lazy wall time.

## 2026-06-07 `js_in` Attribution Check

Purpose: test a concrete ambiguity in the property-runtime lead. `ytcfg.get` uses `k in ytcfg.d()`, and current `js_in` routes through `obj_get_by_name`, so `in` could have been hiding inside the broad property-get bucket.

Change:
- Added env-gated builtin counters for `js_in` calls, target kind, found/missing outcome, and key kind.
- This is diagnostics only; it does not change lookup behavior.

Validation:
- Build passed: `.tmp/current/build-jsin-counters2.*`.
- Smoke `.tmp/current/jsin-counter-smoke.js` returned `true:true:false:true`.
- Smoke counters: `calls=4 object=4 found=3 missing=1 key smi=1 string=3`.

Artifacts:
- Invalid first pass: `.tmp/current/youtube-jsin-counters-current.*`.
  - Not a latency baseline because it compiled/wrote the QuoteLang DOM runtime extension: `installModernDomCore=55526ms`.
- Valid warm pass: `.tmp/current/youtube-jsin-counters-warm.*`.
  - `elapsed=28.00s`, `applyInlineScripts.done=21978ms`, `navigate.done=25013ms`, `browse.waitVideoFrame=25027ms`, `browse.renderFrameInitial=27487ms`.
  - Page summary: `setup=1622ms`, `compile=3012ms`, `exec=14638ms`, `lazyCompile=1373ms`, `allocTotal=1550889168`, `totalApply=21970ms`.
  - `script#36 total=12027ms`, `exec=10870ms`, `lazyCompile=978ms`, `allocTotal=651314136`.
  - `script#36 jsIn: calls=3222 object=3222 found=2132 missing=1090 key string=3222`.
  - Same script comparison: `dynGet calls=316607 probes=343601`, `dynSet calls=135156 probes=319566`, `flags get=54772`, `objFlags shapeSteps=134193`, `setExisting scanSteps=217461`.

Read:
- `js_in` is not a big hidden cause of the hot property-runtime bucket. It is only about `3.2k` calls in `script#36`, while dynamic-map and shape/flag paths are one to two orders of magnitude larger.
- Do not prioritize an `in` fast path next. It may be a cleanup later, but current data does not support it as a latency lever.
- The measured hot path is still broad generic property/runtime plus allocation/GC/compile-lazy work, not a `ytcfg` special case.
