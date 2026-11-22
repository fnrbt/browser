# Engine continuation plan

2026-11-11. Starting revision: `368886a9`. This plan follows the investigation of five array-runtime bugs and the shared-backend / document-world architecture review. It supplements [STATUS](STATUS.md), not a new competing merge queue.

## Decision

Keep the baseline JS engine, shared CPS/backend, moving generational collector, and the planned shared document heap. Do not rewrite the engine, fork the generic IR, or make HL page-JS completeness a prerequisite for the browser.

Change the priority: establish semantic and memory-safety contracts before expanding the interactive VM surface. A language-name count is a guardrail, not evidence of semantic separation. Static render equality is a prerequisite, not evidence of a correct interactive document lifecycle.

## Starting evidence and limits

- Five baseline runtime bugs reproduced against Node: invalid numeric Array lengths accepted; invalid array callbacks ignored; present `undefined` elements skipped; numeric string lengths/indices not coerced; invalid `Array.from` mappers accepted.
- The five bugs are fixed in the working tree in `compiler/QuoteLang/ArrayRuntime.fs`, its `JsHeap` bindings, and `app/src/Sim/SuspendConformanceTests.fs`. Stage 0's focused verification is complete; no commit or merge was made.
- The first build used stale restore assets and failed in `platform/src/ImageDecode.fs` with missing `Rbt.Image` types. A normal restoring build resolved this; the final app build and runtime snapshot succeeded. Existing FSharp.Core downgrade warnings remain.
- `compiler/JavaScript/JavaScriptPack.fs` currently registers only its name/source inputs. JS backend extraction is still ahead, despite the substantive F# pack work.
- QuoteLang's `CompileOptions.Allocation` has no enforcement found in the review. `defineBuiltinsNoGc` records a caller-visible promise that baseline trusts when deciding to publish roots. This is an enforcement gap, not a proven incorrectly annotated builtin.
- `engine/vm/VmEntry.fs` supplies a static-render oracle entry. The persistent document world remains a destination.
- Recorded GC measurements, not remeasured here: about 44 ms to promote 13.8 MiB and about 1.5 seconds for a large full collection. Low-survival churn results alone do not establish interactive latency.

## Execution rules

1. One integration owner and one verification job at a time. Use `tools/heavy.sh` in the background with explicit time/memory caps; do not bypass the memory gate or increase parallelism to clear the queue.
2. Preserve the existing verification queue order. No unrequested merges from an implementation worktree. Verify each candidate on its actual integration base in a clean verification worktree.
3. Every source change states its semantic invariant and narrow regression. Mechanical extraction must not also change behavior, representation, or optimization policy.
4. Compiler names remain opaque. Runtime semantics belong in runtime/pack operations, not special cases for JS property/global names.
5. Stop after a build failure. Record the failing stage; never continue tests on stale assemblies or a partial snapshot.
6. Existing known failures remain explicitly identified. No broadened xfails, deleted failing behavioral assertions, or new allowlist entries to make a change appear green.

## 0. Close the current array fix

**Files:** `compiler/QuoteLang/ArrayRuntime.fs`, `JsHeap.fs`, `Compile.fs`; `app/src/Sim/SuspendConformanceTests.fs`.

- Validate numeric constructor lengths before allocation; do not reinterpret an invalid number as an element or silently truncate an unsupported capacity.
- Validate callbacks before iteration, including empty receivers, in the affected array methods. Validate a supplied non-undefined `Array.from` mapper before fast-copy dispatch.
- Separate property existence from value reads. Preserve present undefined values, holes, inherited indices, getter receiver identity, and one getter invocation per actual read.
- Implement coercion and integer/infinity bounds consistently for lengths and indices. Retain dense-array fast paths and avoid allocating a string character just to test whether a string index exists.
- Check regression expected values against Node, then run focused baseline and HL cases plus the same baseline cases under GC stress/poisoning. Include existing holes and Array.from iterator-invalidation cases.

**Exit:** fresh app build and runtime snapshot succeed; focused results recorded; remaining unrelated engine limitations named. Update STATUS without claiming an unrun full gate. Do not conflate this patch with `js-correctness-1`'s -0, ToPropertyKey, or coercion-root changes.

## 1. Establish a trustworthy integration base

**Existing merge order:** `js-correctness-1`, `fcs-lower-ascii`, `picture-srcset`, `fcs-oracle-bugs`, as recorded in STATUS. Recheck tips before acting; this plan does not authorize merging them automatically.

**Snapshot repair, separate commit:** `app/App.fsproj`, `app/src/EngineVm.fs`, `js/Runtime/Snapshot.fs`, and the actual writer entrypoints identified from those files.

- Generate into a unique temporary file beside the destination.
- Validate the finished image and its required entrypoints before publication.
- Rename atomically only after success. A failed producer must fail the build, not touch the prior output.
- Apply the failure/publication contract to the app runtime, engine, and FCS runtime snapshot targets; remove warning-and-continue/touch logic.
- Keep the previous valid image intact on failure. Verify that the next build retries instead of considering the failed generation current.

**Proof:** successful generation/load; deliberately failed generation with an existing image; interrupted generation; missing engine entry rejection. Use throwaway failure injection, not production failure knobs.

**Implementation update:** source changes now cover all three producers. `Js.Program.buildRuntimeSnapshotAtomically`
redirects intermediate images to a unique same-directory staging file, propagates build-time save errors, validates
the staged bytes without mapping a second JIT/heap, and renames only on success. Required browser labels come from
the installer table; the engine also requires its render entry and a matching .NET self-test. Ordinary cache writes
remain best-effort. An abrupt kill may leave a uniquely named staging/temporary file, never the final output;
ordinary exceptions clean up only this attempt's files.

**Safety restriction:** after reporting swap exhaustion, the user first authorized one 2 GiB app build and then
authorized continuation of snapshot verification. Run every check serially through `tools/heavy.sh`, with swap
disabled, at most 2 GiB, explicit timeouts, and no Python orchestration. Do not raise the cap on failure.
Do not mark acceptance gates complete from source review or a successful app build alone.


**Exit:** queue verification is attached to exact revisions; build artifacts cannot falsely claim success; conformance baselines updated only from exercised gates.

## 2. Make JS semantics a shared runtime contract

**Start with:** `compiler/QuoteLang/ArrayRuntime.fs`, `SpecGapsRuntime.fs`, `ForOfRuntime.fs`, `JsHeap.fs`; runtime coercion builtins; baseline and HL operator slow paths.

- Inventory existing implementations of ToPrimitive, numeric conversion, ToIntegerOrInfinity, ToLength, property-key conversion, HasProperty, accessor-invoking Get, and callable validation.
- Choose the existing canonical implementation where correct. Migrate consumers and delete obsolete alternatives; do not add a second helper family beside the first.
- Name raw representation reads distinctly from observable JS property reads. A getter, proxy trap, or coercion can throw, call user code, mutate the receiver, or collect.
- Keep primitive fast paths. Consolidate the observable/coercing slow paths first; do not rewrite the whole baseline compiler.
- Extend Node/Test262 differential cases around operation order, abrupt completion, holes versus undefined, prototypes, and reentrant callbacks. Report baseline and HL separately.

**Proof per operation family:** expected outputs and side-effect order match Node; baseline/HL agree where both support the syntax; user callbacks that collect preserve values. No new compiler branches on JS names.

**Exit:** the affected APIs use one semantic contract. HL remains experimental for page JS; the shared backend still serves runtime and F# compilation.

## 3. Enforce call effects and rooting promises

**Files:** `compiler/QuoteLang/Compile.fs`, `js/Runtime/BuiltinRegistry.fs`, `compiler/IR/BuiltinMetadata.fs`, pack fact registrations, `compiler/CodeGen/LowCodeGen.fs`, and baseline call emission.

- Enumerate caller-visible no-GC declarations and the actual bodies/direct-call edges behind them.
- Check no-GC claims transitively; reject checked allocation or calls to collecting/unknown targets. An indirect call is conservatively collecting unless its contract proves otherwise.
- Make reference parameters/results and relevant effects explicit in the existing builtin/pack descriptor mechanism. Avoid another parallel metadata registry.
- Add diagnostics for missing or inconsistent safepoint/root metadata before removing conservative inference. Preserve node-keyed root lookup and raw-address rematerialization.
- Centralize duplicated call-state handling only after the contract is expressed: operand homes, root publication, allocation-pointer synchronization, and restoration.
- Diagnose and fix the known stress-2048 stale-callee failure using trap mode. Do not merge `gc-stress-2048` diagnostics as a fix.

**Proof:** a deliberately invalid no-GC declaration is rejected; valid leaf operations remain unrooted where safe; affected conformance cases pass under trap/poison and small heaps. Exercise verifier-on and verifier-off collector paths.

**Exit:** the reviewed declaration class cannot silently suppress a required safepoint. The known stale-reference failure is resolved before shared-world JS cutover.

## 4. Simplify the backend without changing behavior

**Order:** continue the family plan in `FCS-JS-SEPARATION-AUDIT.md`; extract common emitter safety machinery opportunistically before moving its callers.

- Move family 12 CSE rules through a narrow state interface, not a pack-owned copy of the optimizer.
- Move builtin facts/operations to their owning pack; keep storage layouts, tracing, calls, and control flow generic.
- Share root/call/store helpers across the two LowCodeGen emission paths. Do not attempt a wholesale emitter merge in the same patch.
- Move JS operator/IC emission only once its rooting contract is covered. Preserve the pack-independent backend dependency boundary.

**Proof:** output hashes unchanged for mechanical moves; language-name gate does not rise; focused behavior and GC gates cover moved emission. Inspect dependencies and semantic ownership in addition to token counts.

**Exit:** each extracted family has one owner and no duplicated fallback implementation.

## 5. Unify storage before loading larger document worlds

**Scope:** array allocation/layout, byte backing stores, packed aggregates, tracing/object maps, snapshot serialization, both language packs.

- Write the actual layout inventory; `docs/HEAP-LAYOUTS.md` is referenced but absent at this starting point.
- Define backend primitives for untraced bytes, traced slots, and root-masked records, with checked size arithmetic and one allocation/scanning contract per storage purpose.
- Remove the 65,534-element F# array limitation. Test boundary sizes, growth, overflow, large allocation, dirty-card scanning, and snapshot round trips.
- Migrate one storage family per change. JS array holes/prototypes/length and F# fixed-array semantics remain language-owned.
- Preserve compact internal F# records. Shared DOM identity does not require every layout/style/DU value to acquire JS shape machinery.

**Exit:** previously capacity-blocked recorded corpus inputs run without truncation; FCS sweep has zero wrong results; JS array and GC gates retain their baseline.

## 6. Deliver the VM by complete document lifecycle slices

Follow `ARCHITECTURE-BOUNDARY.md`'s lifecycle order, not one subsystem at a time:

1. **Persistent static world:** real HTML/CSS, fonts/images, viewport updates, host requests, display-list output, and teardown. No temporary host DOM mirror.
2. **Interaction without JS:** hit testing, scrolling, focus/hover/selection, incremental invalidation, clean-frame behavior.
3. **JS in the same world:** shared node identity and direct DOM behavior; remove the DOM ring/handle path for VM pages at cutover.
4. **Document driver:** parser suspension/resumption, tasks, microtask checkpoints, fetch completion, timers, and input under deterministic scheduling.

For the document-driver cutover:

- Replace `EngineVm.Document.PumpScripts` and the separate advance/finish/checkpoint requests
  with a compiled `documentTick` that owns script selection, completion and checkpoint order.
  The host must not decide which parser or resource task runs next.
- Preserve module scripts during that move: the current pump uses `compileModuleGraph` followed
  by a managed execution entry. Extend the protected native script entry to execute compiled
  module graphs on the current VM stack; the host may fetch bytes and compile, not run the graph
  through another managed entry. Prove imports, thrown values and syntax failures before removing
  the old module execution path.
- Preserve independent per-script deadline scopes, not one timeout around the whole driver.
  Nested scopes must not cancel their enclosing timeout; success, compilation failure and
  protected throws must all release the owned timer. Do not insert a microtask checkpoint
  inside synchronous nested script execution. For module parity, resolution remains outside
  the existing compile/execution watchdog; compilation and the script-boundary checkpoint stay
  inside it.
  The native classic-entry prerequisite now shares managed compilation preparation and owns
  independent deadline tokens. CPS covers protected cleanup and nesting; a timer-inserted
  infinite script exits 124 at its configured 1 s deadline after snapshot restoration.
  Module execution still needs the corresponding current-stack entry at driver cutover.
- Move timer deadline selection into the VM as well. Callbacks already live there, but
  `BrowserTimerRuntime.runFor` currently asks the managed `HostTimer.takeDueTimer` to select
  work. Merely calling that loop from `documentTick` does not complete the ownership move.
  Keep the existing VM-keyed callback state, add a dense live-ID array and ID-to-slot map,
  and preserve earliest-deadline selection with the existing round-robin ID tie break.
  Cache active count and earliest any/kind-3 deadlines; rescan only when a current minimum
  changes. Publish scalar wake hints, never IDs or callback choices. Count-only changes must
  not rearm the native wake timer. Preserve RAF/idle and kind-3 browser-task classification,
  callback clearing/rearming order, async-fetch yielding and per-world clock epochs.
- Feed recorded clock/resource/input events into the driver; return readiness, the next wake
  deadline, window commands and display output. Keep native resource transport separate from
  scheduling policy. Do not introduce a second timer callback registry.
- Reuse the document's VM-owned URL and viewport as author-visible state. Synchronous history
  changes must affect location, document URLs and fetch resolution before the script returns.
  A native ordered window-command queue remains valid output, with a scalar pending-navigation
  query; it must not remain the authoritative location/viewport model.
- Keep initial parser execution distinct from an ordinary timer turn, and preserve the
  checkpoint-only path for a non-replacing `javascript:` navigation.
- Prove parser-blocking/deferred/async script order, task-to-microtask checkpoints, equal-deadline
  timer order, callback exceptions, navigation cancellation and world isolation with deterministic
  multi-frame scenarios before deleting the managed orchestration.

At step 3, prove inherited/prototype behavior, callback reentrancy, synchronous layout queries, parser-blocking scripts, mutation delivery, navigation disposal, and no retained references to a dead world.

Representation obligations: projected DU values must retain F# value semantics if they escape; CSSOM objects must have their proper identity rather than reuse the element object; shared host buffers must not violate JS copying/mutation semantics.

**Proof:** recorded bytes/fonts/clock for differential runs; persistent multi-frame scenarios, not only static snapshots; GC stress/trap/small-heap VM legs; actual headed verification of rendering changes.

## 7. Cut over on measured behavior and containment

- Retain the existing VM target of at most 1.25x .NET first-frame and relayout time, measured on the same corpus and resources.
- Add actual interactive allocation/survival, promotion, full-GC pause, and peak-live-memory measurements. Choose explicit tail-latency limits from the frame budget before declaring readiness.
- Reduce duplicated retained layout/style data and unnecessary promotion first. If full collections remain unacceptable, choose incremental old-generation work from those measurements; do not assume nursery tuning solves it.
- Isolate untrusted document worlds in processes before broad use. A shared heap deliberately places renderer state in the JIT's failure domain; process isolation is not itself a complete OS sandbox.
- Make VM mode default only with no unexplained oracle differences, passing relevant safety gates, and lifecycle/performance criteria met. Keep .NET as a test oracle, not a permanent second product path.

## Next-session handoff

1. Read STATUS, this plan, and current worktree changes; do not assume the starting revision or queue tips still hold.
2. Finish and record stage 0 verification if pending. Never use a pre-fix binary to close it.
3. Complete the existing integration queue and snapshot publication repair before starting another large feature branch.
4. Then take one semantic/effect/storage family at a time. Attach changed invariant, precise repro, exercised command, and result to each handoff.

## Stage 0 verification result

Completed 2026-11-11 against freshly built assemblies and runtime snapshot:

- Build: `tools/heavy.sh -t 600 -m 4 dotnet build app/App.fsproj --no-restore`, after a successful restoring build; zero errors.
- Node 24.22.2: all 13 `array-runtime-contract-*` expected outputs matched.
- Focused baseline: 17 pass, zero failures.
- Focused HL: 16 pass, one existing xfail (`pristine-spread-destructure-from-observe-patch`, undefined `arguments` in the HL function), zero failures. All 13 new cases pass.
- Same baseline selection with `JS_GC_STRESS=4096 JS_GC_POISON=1 JS_GC_VERIFY=16`: 17 pass, four minor collections, zero failures.
- Accessor-setter overflow table: zero in all three runs.

The selection was the 13 new cases plus `array-literal-holes`, `array-literal-holes-methods`, `pristine-spread-destructure-from-observe-patch`, and `corejs-concat-spreadable`, using `SUSPEND_ONLY` and `--suspend-conformance-test`. HL used `SUSPEND_TIER=hl`. Checks ran serially through `heavy.sh` at 3 GiB. Full conformance, full GC gates, FCS sweep, and browser checks were not run; published whole-suite baselines are unchanged.

Two separate syntax/lowering limitations surfaced while constructing the regressions: numeric getter literals (`get 0(){...}`) are rejected by the parser, and HL computed `delete` reports `Invalid primop: LowBuiltin "obj_delete_by_key" with 2 args`. The tests now express the same getter and cleanup semantics using `Object.defineProperty` / `Reflect.deleteProperty`; those limitations are not fixed by this patch.

Next action: integrate this verified working-tree patch through the existing queue discipline, then stage 1. Do not restart stage 0 unless the patch or its integration base changes.

## Snapshot repair verification result

The single approved command completed successfully:
`tools/heavy.sh -t 300 -m 2 dotnet build app/App.fsproj -p:EngineSnapshot=false`.
It reported zero errors (existing warnings remain). Its output showed the base image and then the 14-thunk browser
image written to the same uniquely named `.staging` path; the producer then validated and published the final
`js-runtime-blv4.snap` and reported ready. No Python orchestration was used.

Continued verification after user approval (serial, no Python, 1 GiB for in-process F# probes and reloads,
2 GiB for real producers/builds):

- A throwaway F# probe called the real publication transaction and validator without initializing a second JIT/heap.
  Callback failure after a complete stage write, an exclusive-file-lock write failure, and required engine-entry
  validation failure all preserved the published image's SHA-256 and exact last-write timestamp. Environment settings
  were restored and each ordinary failure cleaned up its own staging file.
- The validator rejected a truncated image and a wrong build key. A subsequent transaction published a valid image.
- A process was killed after reporting its staged image ready. A new process confirmed the final image's bytes and
  timestamp were unchanged, then published successfully using a different stage without consuming the orphan.
- The actual app `RuntimeSnapshot` MSBuild target was forced out of date by temporarily advancing `App.dll`'s timestamp.
  With `DOTNET_HOST_PATH=/bin/false`, it returned error MSB3073/exit 1 and left snapshot bytes and timestamp unchanged.
  The next invocation with the real host regenerated and published the complete image. The assembly timestamp was restored.
- A fresh app process loaded that published image and restored all 14 thunks (`SUSPEND_FILTER=__no_case__`):
  a loader smoke check, not a conformance-suite result.
- `tools/heavy.sh -t 300 -m 2 dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -m:1`
  passed with zero errors and published its validated base runtime extension.

Before the validator repair, the full engine build was attempted once:
`tools/heavy.sh -t 900 -m 2 dotnet build app/App.fsproj -p:EngineSnapshot=true -m:1 --no-restore`.
It failed after 3m41s with `OutOfMemoryException` in `LowIR.validateSemanticBuiltinDomains`, reached during engine
code generation; the producer exited 134 and MSBuild returned error MSB3073. The cap was not raised and the build
was not retried. After failure there was no published engine snapshot and no leftover engine staging file:
only the previously published JS runtime snapshot remained in the app output directory.

At that point engine publication success, its .NET-oracle self-test, and fresh-process engine reload remained
blocked/unverified. No broad suites were run for that snapshot change.

## Validator memory repair

`compiler/IR/LowIR.fs` now validates iteratively. Consecutive `.body` edges are counted rather than allocated;
branch breadcrumbs are retained only where needed, and diagnostic strings are materialized only for mismatches.
This removes quadratic copying along valid binding chains and avoids recursive traversal. Domain rejection rules,
diagnostic paths and depth-first error order are unchanged.

`test-cps/LowIROptimizeTests.fs` adds valid and invalid 30,000-node chains plus ordered rejection across both
branch forms, multiple labels, loops and catch continuations. After fixing two compile-time annotation/pattern
issues, `tools/heavy.sh -t 300 -m 2 dotnet build test-cps/Test.fsproj -m:1 --no-restore` passed. A throwaway FSI
runner installed the F# pack and invoked only `LowIROptimizeTests.runAll` under a 1 GiB/no-swap cap; all cases,
including the three regressions, passed. This was not a full test-cps run.

The full engine snapshot build was retried once, serially at the unchanged 2 GiB/no-swap cap:
`tools/heavy.sh -t 900 -m 2 dotnet build app/App.fsproj -p:EngineSnapshot=true -m:1 --no-restore`.
The app and FCS compiler rebuilt, runtime snapshots were regenerated, and engine compilation passed the repaired
validator. All 1,434 engine functions compiled; emission reported 839,886 blocks and 19,090,685 code bytes.

The next allocation failed with `OutOfMemoryException` at `StructuredAsm.fs:806`: `Map.map` creates the label-to-byte-offset
map from the label-to-block map. The producer exited 134, MSBuild failed, and the overall command took 6m06s.
No engine snapshot or engine stage remained afterward; the normal JS runtime snapshot remained published.
The cap was not raised and no further run was started. Engine publication success, self-test and fresh-process
oracle reload remain **blocked/unverified**. Temporary probe files were removed.

The next repair targeted label-map ownership at the LowCodeGen/StructuredAsm boundary. The failure site was
established; the full retained-memory contribution of each representation was not measured.

## Label map memory repair

`CFunc.LabelMap` is now `IReadOnlyDictionary<string, int>`. Both `StructuredAsm.lowerToCfg` and LowCodeGen pass
their existing owned dictionary rather than copying it into an immutable map before emission. Emission reads
block indices without mutation and materializes only the final immutable label-to-byte-offset map, preserving
the downstream API. Labels sharing a block and unreachable labels (offset -1) are retained. Placement roots
remain separate from diagnostic labels.

`test-cps/StructuredAsmTests.fs` is registered in the normal runner. The test project built at 2 GiB/no swap;
a throwaway FSI runner invoked only `StructuredAsmTests.runAll` at 1 GiB/no swap. All three cases passed:
exact emitted bytes/placement roots/independent output mapping; internal call and LEA displacements plus
external address-patch offsets, kinds and targets; and 30,000 labels retaining original block indices and
correct output offsets.

The full engine snapshot build was retried once, serially at the unchanged 2 GiB/no-swap cap:
`tools/heavy.sh -t 900 -m 2 dotnet build app/App.fsproj -p:EngineSnapshot=true -m:1 --no-restore`.
App and FCS runtime snapshots regenerated successfully. Engine code generation again compiled all 1,434 functions
and emitted 19,090,685 bytes. This time final label-map construction completed; the next allocation,
`code.ToArray()` at `StructuredAsm.fs:808`, threw `OutOfMemoryException`. The producer exited 134, MSBuild returned
MSB3073, and the overall command took 6m02s. This establishes progress through the previous failing operation,
not a measurement of the peak-memory reduction.

No engine snapshot or staging file remained afterward; only the normal JS runtime snapshot was published in the
app output directory. Engine publication success, self-test and fresh-process oracle reload remain **blocked**.
The cap was not raised, no further run was started, and temporary probe files were removed.

## Exact-size emission repair

`StructuredAsm.emitWithAddrPatches` now uses the final relaxed block offsets and size to allocate its returned
`byte[]` once, writes through a checked cursor, and patches that array in place. There is no final `ToArray`,
trimming or buffer copy. Size arithmetic rejects overflow; block-start, encoding-length and final-cursor checks
reject inconsistencies. Return bytes are encoded once and their actual length is shared by sizing and emission.

The test project built at 2 GiB/no swap. All six `StructuredAsmTests.runAll` cases passed in a focused FSI run at
1 GiB/no swap: previous placement/label/relocation checks plus forward/backward short/near branches, conditional
fallthrough and explicit false jumps, seven-byte condition encoding, and implicit returns. One initial fixture
used an empty return target that branch folding legitimately eliminated; it now has a real instruction so it
exercises a near jump rather than expecting an optimization not to run.

The full engine snapshot build was attempted serially at the unchanged 2 GiB/no-swap cap:
`tools/heavy.sh -t 900 -m 2 dotnet build app/App.fsproj -p:EngineSnapshot=true -m:1 --no-restore`.
It exited 143 after 4m57s, during LowIR lowering and before the large engine emitter ran. The user journal identified
`run-p171108-i173118.scope` as `oom-kill`, with a 2 GiB peak. Kernel accounting at 2026-11-11 06:59:52 reported
usage/limit 2,097,152 KiB and swap usage/limit zero. The engine process had 1,907,832 KiB anonymous RSS; the build
host had 65,276 KiB anonymous RSS. This was a cgroup kill, not another managed `ToArray` exception or the 900s timeout.
The killed attempt's uniquely named stage was removed; no engine snapshot was published.

### Retained compiler-state measurement

A temporary C# reflection host invoked the existing app engine-snapshot entry point, with the app's base directory
and dependency resolver. It watched existing stage log lines only after the 14-thunk browser image was staged,
forced full managed collections at the engine stage boundaries, and recorded `GC.GetTotalMemory(true)`,
`GC.GetGCMemoryInfo()` and process RSS. It deliberately threw a controlled exception before code generation;
the snapshot transaction cleaned up its own stage. No production instrumentation or forced collections were added.
The host built at 1 GiB and ran at 2 GiB/no swap; it completed successfully in about 3m40s including its build.

| Before stage | Live managed MiB | Committed managed MiB | Process RSS MiB |
| --- | ---: | ---: | ---: |
| CPS conversion | 582.34 | 893.25 | 1570.33 |
| Linearization | 837.94 | 1250.91 | 1710.23 |
| LowIR lowering | 882.00 | 1116.37 | 1574.84 |
| Code generation | 926.96 | 1227.24 | 1739.09 |

These are retained-state observations after diagnostic collections, not the unmodified build's peak, and the
measurement host does not include a concurrent MSBuild parent. They do not identify individual object owners.
At this measurement point the six emitter regressions passed, but full engine publication, self-test and
fresh-process oracle reload were still blocked/unverified. Those temporary hosts and fixtures were removed.

### Compiler ownership repair

A second bounded baseline probe stopped before CPS and inspected frontend static roots. It found one cached
`FSharpCheckProjectResults`, 199 `nominalTypes` entries, four `topConstantBodies` entries, generated structural
helpers, and custom equality/hash callbacks retaining the lowering `Env`. Live managed memory was again 582.34 MiB.

The working-tree repair gives those roots explicit owners:

- `TypedLower.buildEntryMain` clears entry-local type/body/helper state and resets custom callbacks in `finally`.
  The returned HighLang tree owns its generated functions; shared emitter hooks still restore on failure.
- `TypedFrontend` retains checked projects only inside `withCachedProjects`. Nested scopes share the outer owner;
  its `finally` drops the cache. Whole-file metadata lookups and explicit multi-entry callers use this scope.
  Ordinary engine-entry lowering does not cache checked projects. The checker itself is already local; internal
  FCS caches are not claimed to be eliminated.
- `Js.Compile.Compile` separates CPS/linearity, LowIR lowering, and code generation with non-inlined helpers.
  Completed stages no longer keep their local predecessor graphs alive through downstream work. The original
  HighLang argument is still owned by the caller/worker closure; no claim is made that it has been released.

App and FCS compiler builds, including their runtime snapshots, passed serially at 2 GiB/no swap. No production
collections, cap increases, or changes to compiler output contracts were added.

The same temporary host then inspected the repaired binaries and collected at the same stage boundaries:

| Before stage | Live managed MiB | Committed managed MiB | Process RSS MiB |
| --- | ---: | ---: | ---: |
| CPS conversion | 125.67 | 492.38 | 1025.66 |
| Linearization | 380.88 | 1181.77 | 1662.22 |
| LowIR lowering | 383.06 | 934.98 | 1414.45 |
| Code generation | 360.97 | 875.63 | 1407.14 |

The inspected nominal-type/body/helper collections were empty, the checked-project cache was null, and the custom
callbacks no longer captured the lowering environment. The probe completed in 3m26s at 2 GiB and deliberately
stopped before codegen; its transaction removed the stage. These remain post-collection measurements, not peak
build memory or proof of engine publication.

A separate temporary host checked behavior in one process at 2 GiB: a missing entry failed, then
`stringOverloadsBench` compiled and executed with custom equality/hash; `cellRecordI8` and `cellUnionI8` compiled
through the explicit multi-entry cache scope. All three checksums matched their .NET implementations at eight
iterations (`-6326183813851408538`, `6889604776462267878`, `8518567337496351314`, respectively).

The uninstrumented full engine snapshot build then passed under the unchanged 2 GiB/no-swap cap in 4m05s:
`tools/heavy.sh -t 900 -m 2 dotnet build app/App.fsproj -p:EngineSnapshot=true -m:1 --no-restore`.
It compiled all 1,434 functions, emitted 19,090,685 bytes, staged a 26,300,919-byte image with 15 thunks, and
matched the .NET self-test (10 display operations) before atomic publication. This resolves the capped-build
blocker above without unconditional production collections.

A fresh app process loaded the published image, restored all 15 thunks and rendered a different paragraph fixture:
`tools/heavy.sh -t 90 -m 2 dotnet app/bin/Debug/net10.0/App.dll --engine-diff /tmp/compiler-ownership-reload.html 200 100 --summary`.
The .NET and VM display lists each contained 16 operations, with zero differences (exit 0, 1.89s).
Temporary measurement/smoke hosts and the reload fixture were removed. At that point no broad gates had been rerun.

## Regression verification of 3e179a35

All runs were serial, in the background through `tools/heavy.sh`, capped at 2 GiB with swap disabled.
No Python sweeps, branch integrations or failure-allowlist changes were performed.

| Check | Result |
| --- | --- |
| Baseline suspension conformance | 876 total: 827 pass, 44 xfail, 5 fail; exit 1 |
| HL suspension conformance | 876 total: 413 pass, 453 xfail, 5 fail, 5 skipped; exit 1 |
| JS runtime | 434/436; only the two known named-write IC counter failures, correct values; exit 1 |
| CPS | Fresh build and suite passed with `JS_SNAPSHOT_AUTO=0`; exit 0 |
| GC stress 4096 | 829 pass, 44 xfail, 3 fail; JS runtime 434/436; gate exit 1 |
| GC stress 16384 | 829 pass, 44 xfail, 3 fail; JS runtime 434/436; gate exit 1 |
| Engine oracle | Build/self-test passed; sim suite 312/312; 82 sim comparisons and 7 corpus cases passed existing allowlists; exit 0 |

Both ordinary conformance tiers fail the same cases:
`typedarray-iter`, `typedarray-iter-kinds`, `gc-array-iter-kinds`, `array-length-assignment`, and
`array-of-and-concat`. Stress gates used per-case world resets; only the three typed-array cases failed there.
Typed-array iterators yield undefined instead of their stored values. The indexed-read path to investigate is
`ArrayRuntime.itemAt` -> `JsHeap.getByStringInvokingAccessors` -> `baseline_named_get`; that mapping is source
evidence, not yet a proved root cause.

A separate bounded Node/engine probe isolated the sparse-array behavior without stress: define a configurable
getter at `Array.prototype[1]`, then call `Reflect.deleteProperty(Array.prototype, '1')`. Both report successful
deletion, but this engine still reports membership, an own property, and a descriptor; Node reports none.
For a length-three array containing only element zero, the engine then finds undefined at index one and concat
materializes that index. Node returns index -1 and preserves the hole. The temporary probe was removed.

The requested runs required two gate-safety repairs:

- `gc-stress-gate.sh` previously launched a sibling systemd scope capped at 8 GiB, escaping the outer cap.
  Its command runner now uses heavy.sh and preserves per-command timeouts inside an enclosing scope.
  Both full stress runs exercised this change (including the write-barrier lint).
- `engine-oracle-gate.sh` now builds with `-m:1`; its usage example uses the tested 2 GiB cap.

The oracle run took 9m48s. While its build was running I edited the usage comment; the shell later emitted
`rep: command not found` at the build-log display line. The current file contains the correct `grep` command.
The raw build log independently confirms zero build errors, the 10-op .NET self-test, and snapshot publication;
the following sim and corpus comparisons ran successfully. This warning was not a comparison failure.

Retained logs:

- 4096 stress: `/tmp/tmp.Z2b5CVV9aq`
- 16384 stress: `/tmp/tmp.4YReL2yLCr`
- Engine oracle: `/tmp/engine-oracle.XS0855`

## Typed-array reads and configurable deletion repair

`JsHeap.getByStringInvokingAccessors` now uses `baseline_indexed_get`: proxy dispatch followed by
`obj_get_by_val`, with accessor invocation preserved. The previous named-only lookup bypassed typed-array
indexed storage. Root arguments and the result classification are declared in the JavaScript language pack;
the shared compiler still treats JavaScript names as opaque.

`reflect_delete_property` now checks own-property flags and configurability, clears dense array slots where
applicable, and removes dynamic-map or hidden-shape properties without invoking their getters or setters.
Accessor metadata is cleared on a private shape before its slot is tombstoned. Compilation follows its
property-flag dependency; symbol keys use the existing runtime dispatch cell.

The inherited-index fixture asserts that deletion removed both ownership and the descriptor, then restores
the original index and length descriptors (including absence). Restoring length with assignment was caught
by `builtin-prototype-methods-not-enumerable`: it created an enumerable property on this runtime's prototype.
The added deletion contract covers inherited versus own accessors, nonconfigurable accessors, numeric keys,
array holes and unchanged length, and verifies that no accessor runs.

The contract uses `Object.prototype.hasOwnProperty.call`, as the neighboring fixture does. Direct inherited
`o.hasOwnProperty(...)` still hits the existing HL failure recorded for `keys-undefined-valued` and
`in-and-hasown-with-accessors`; this repair does not claim to fix it. No xfail or expected-output changes.

Verification of the repair (serial, background, heavy.sh, 2 GiB/no swap):

| Check | Result |
| --- | --- |
| Build and JS runtime snapshot | Passed; 14 browser runtime thunks; engine snapshot explicitly excluded |
| Fixture followed by prototype-enumerability check | 2/2 passed |
| Baseline suspension conformance | 877 total: 833 pass, 44 xfail, no failures; exit 0 |
| HL suspension conformance | 877 total: 419 pass, 453 xfail, 5 skipped, no failures; exit 0 |
| GC stress 4096 | 833 pass / 44 xfail; JS runtime 434/436 with only known IC counter failures; gate exit 0 |
| GC stress 16384 | 833 pass / 44 xfail; JS runtime 434/436 with only known IC counter failures; gate exit 0 |
| Node affected-contract oracle | 20 cases, zero mismatches |

Both full conformance runs ended with zero accessor-setter overflow entries. Engine oracle and CPS results
above are historical verification of `3e179a35`, not reruns of this repair.

Both stress gates passed write-barrier lint and used poisoning plus heap verification. The two runtime
failures returned the correct values; only their known named-write IC counter bounds failed. Logs:
`/tmp/tmp.pSX3fWZt2v` (4096), `/tmp/tmp.JyyGB05nt7` (16384). Temporary diagnostic scripts were removed.

**Next:** resume the first queued branch's remaining verification on an updated integration candidate.
Do not carry historical gate results forward as verification of a new merge.

## Current-master candidate for js-correctness-1

Runtime repairs were committed as `4ca7b7e4`. Detached test merge `e4366681dc46345500fcd0af8df51d61645f7e7b`
combines that master with `js-correctness-1` (`6a89b5fb`) in
`/home/dave/Dev/browser-verify-codex-js1`. It merged without conflicts and began verification with a clean
worktree. This is not a merge into master.

All runs use heavy.sh in the background, serially, with a 2 GiB cap and swap disabled:

| Candidate check | Observed result |
| --- | --- |
| Fresh app build and JS runtime snapshot | Passed; engine snapshot excluded |
| Baseline conformance | 884 total: 841 pass, 43 xfail, no failures |
| HL conformance | 884 total: 424 pass, 455 xfail, 5 skipped, no failures |
| Aggregate tests | sim 312/312, chrome 55/55, DOM 10/13, storage 44/44, JS runtime 434/436; only known failures |
| GC stress 16384 | Gate exit 0; conformance 841/43, runtime 434/436; log `/tmp/tmp.be54SYaHzs` |
| CPS | Fresh build and run with `JS_SNAPSHOT_AUTO=0` passed |
| FCS harness | Fresh build and runtime snapshot passed |
| Full FCS sweep | 201 rows: 200 green, 1 existing `Regex.Replace` refusal, zero wrong answers; exit 0; 29m53s |
| Representation table | 304 cells ok, zero wrong or refused; `/tmp/js1-repr-results.tsv` |
| Language-name failure predicates | Throwaway Node translation: 27 shared-compiler files, zero violations; no Python executed |
| Headless browse | lobste.rs and react.dev rendered to completion, all reported script runs completed without errors |

The candidate ended at the same commit with a clean worktree. The Node check implemented the existing
language-name gate's comment/string stripping, token counts, namespace exclusion, pack-reference prohibition
and baseline comparisons; it did not update the baseline. Its temporary script was removed.
The Python gate itself was not executed. Headless browsing is not a visual-correctness claim.

The outstanding sweep, representation and browse checks from the original handoff completed on this
updated candidate. `js-correctness-1` was merged into master as `f8376828`; comparison against `e4366681`
showed no differences outside the two verification documents. Conformance baselines were updated to
841/43 (baseline) and 424/455/5 skipped (HL). Next: verify `fcs-lower-ascii` on this merged state.
Engine oracle, DOM stress leg and stress 4096 were not rerun on this candidate; their older results remain historical.

## Current-master candidate for fcs-lower-ascii

Detached candidate `ef94cd2992359c85926bd86bdd54a57f91c8fc6d` combines master `51bccb61` with
`fcs-lower-ascii` (`db055439`) in `/home/dave/Dev/browser-verify-codex-ascii`. It began clean and changes only
`js/FSharpRuntime/FSharpRuntimeBuiltins.fs`: four-code-unit ASCII scans/rewrites for lower/upper casing,
with the existing .NET-backed fallback for any non-ASCII code unit. Shared compiler and JS engine sources
are unchanged from the verified JS integration.

Fresh app and FCS harness builds, including their runtime snapshots, passed. The engine snapshot was excluded.
All verification runs remain serial, backgrounded through heavy.sh, capped at 2 GiB with swap disabled.
The existing Unicode string-case row covers every BMP code point, astral pairs, lone surrogates and
non-ASCII units at each position modulo four; the full sweep includes that row and the four other Unicode rows.

| Candidate check | Observed result |
| --- | --- |
| Baseline conformance | 884 total: 841 pass, 43 xfail, no failures |
| HL conformance | 884 total: 424 pass, 455 xfail, 5 skipped, no failures |
| Aggregate tests | sim 312/312, chrome 55/55, DOM 10/13, storage 44/44, JS runtime 434/436; only known failures |
| GC stress 16384 | Gate exit 0; conformance 841/43, runtime 434/436; log `/tmp/tmp.SB5TlmLrvh` |
| CPS | Fresh build and run with `JS_SNAPSHOT_AUTO=0` passed |
| Full FCS sweep | 201 rows: 200 green, one known unsupported `Regex.Replace` refusal, zero WRONG; all five Unicode rows green |
| Headless browse | `lobste.rs` and `react.dev` reached `RENDER-COMPLETE`; all logged page scripts completed without script errors |

Candidate HEAD remained `ef94cd2992359c85926bd86bdd54a57f91c8fc6d`, with a clean worktree after verification.
The full sweep includes representation rows; the separate 304-cell representation table was not rerun.
Engine oracle/snapshot, DOM stress, stress 4096 and the language-name script were not rerun for this
one-file F# runtime change. Browse results are execution checks, not headed visual verification.

`fcs-lower-ascii` was merged as `fab9ba6`; its sources match verified candidate `ef94cd29`.

## Current-master candidate for picture-srcset

Detached candidate `2132a47baa871096b4dfa25b49261d3cec1af795` combines master `fab9ba6` with
`picture-srcset` (`2e9b9fc9`) in `/home/dave/Dev/browser-verify-codex-picture`. It began clean.
Verification remains serial, backgrounded through `heavy.sh`, capped at 2 GiB with swap disabled.
This candidate includes engine changes, so verification includes the engine snapshot, oracle and a
headed check of `tests/rendering/picture-srcset.html`.

Fresh app and FCS harness builds passed, including JS/runtime and engine snapshots. The engine snapshot's
10-op self-test matched .NET. The first engine-enabled build stopped because this new worktree had no
FCS harness restore assets; building that prerequisite first resolved it. No gates ran after the failed build
until the engine-enabled build succeeded.

| Candidate check | Observed result |
| --- | --- |
| Baseline conformance | 884 total: 841 pass, 43 xfail, no failures; accessor-setter overflow 0 |
| HL conformance | 884 total: 424 pass, 455 xfail, 5 skipped, no failures; accessor-setter overflow 0 |
| Aggregate tests | sim 320/320, chrome 55/55, DOM 10/13, storage 44/44, JS runtime 434/436; only the three known DOM failures and two named-write IC counter failures |
| GC stress 16384 | Gate exit 0; conformance 841/43, runtime 434/436; log `/tmp/tmp.mi166wKD8m` |
| CPS | Fresh build and run with `JS_SNAPSHOT_AUTO=0` passed |
| Engine oracle | Sim 82/82, corpus 7/7 within unchanged allowlists; logs `/tmp/engine-oracle.kW2kMP` |
| Full FCS sweep | 202 rows: 201 green, one known unsupported `Regex.Replace` refusal, zero WRONG; `render:imageSourceBench` matched .NET |
| Headless browse | `lobste.rs` and `react.dev` reached `RENDER-COMPLETE`; all logged page scripts completed without script errors |
| Headed picture fixture | At 1x: red, green, blue, yellow. At 2x: green, green, blue, green; density-selected images retain their CSS size. Screenshots inspected at `/tmp/picture-candidate-1x.png` and `/tmp/picture-candidate-2x.png` |

Corpus mismatches remain the previously allowlisted github (6,708), python-docs (84,064) and react (2,627);
the other four recorded pages matched exactly. Passing the oracle gate does not mean those three pages
match .NET. No allowlist was relaxed.

Headed verification used Xvfb without TCP listening, with access control disabled for the local test
display because the native X11 client could not connect to the Xauthority-protected display.
The first launcher also stalled in `stty size` under a pseudo-terminal; launching without a PTY resolved that.
The headed browser was left running with a one-hour deadline and 1 GiB cap; each control client had a
separate 1 GiB cap, keeping this interactive scenario's combined cap at 2 GiB.

Candidate HEAD remained `2132a47baa871096b4dfa25b49261d3cec1af795`, with a clean worktree after verification.
No source changes or allowlist updates were needed. Separate representation-table, DOM-stress and
stress-4096 runs were not repeated. The language-name script was not rerun: shared compiler inputs
are unchanged, and no Python was launched.

`picture-srcset` was merged as `b8fca222`; its sources match verified candidate `2132a47b`.
The sim baseline is now 320/320. Next: verify `fcs-oracle-bugs` against the resulting master before
changing its oracle allowlists. The prior headed verification browser was closed before the next heavy run.

## Current-master candidate for fcs-oracle-bugs

Detached candidate `74ffc80901f62c3b0ca382055da953c5852536e2` combines master `a4ff9547` with
`fcs-oracle-bugs` (`9fec77e8`) in `/home/dave/Dev/browser-verify-codex-oracle`. It began clean.
The branch changes the F# runtime and typed lowering for string splitting, floating-point parsing and
midpoint rounding, with three corresponding FCS sweep rows. Shared compiler/IR and codegen are unchanged.
Verification runs remain serial, backgrounded through `heavy.sh`, capped at 2 GiB with swap disabled.
Oracle allowances will only be lowered against observed candidate output; remaining reasons must still apply.

Fresh FCS harness and engine-enabled app builds passed, including their runtime snapshots. The engine
snapshot's 10-op self-test matched .NET. The existing new sweep rows cover split overloads/counts/options,
parse rejection and NumberStyles, and every midpoint-rounding mode with and without digits.

| Candidate check | Observed result |
| --- | --- |
| Baseline conformance | 884 total: 841 pass, 43 xfail, no failures; accessor-setter overflow 0 |
| HL conformance | 884 total: 424 pass, 455 xfail, 5 skipped, no failures; accessor-setter overflow 0 |
| Aggregate tests | sim 320/320, chrome 55/55, DOM 10/13, storage 44/44, JS runtime 434/436; only the three known DOM failures and two named-write IC counter failures |
| GC stress 16384 | Gate exit 0; conformance 841/43, runtime 434/436; log `/tmp/tmp.kKwMkJkkPD` |
| CPS | Fresh build and run with `JS_SNAPSHOT_AUTO=0` passed |
| Updated corpus allowance | Seven cases, zero failing with React removed; output `/tmp/oracle-candidate-lowered`. Five pages match exactly; GitHub and Python docs retain capacity refusals |
| Full FCS sweep | 205 rows: 204 green, one known unsupported `Regex.Replace` refusal, zero WRONG. All three new Split/parse/rounding rows match .NET |
| Headless browse | `lobste.rs` and `react.dev` reached `RENDER-COMPLETE`; all logged page scripts completed without script errors |
| Initial engine oracle | Sim 82/82 matched. React 12,337 ops matched exactly (previously 2,627 differing); corpus gate failed only because its allowance could be removed. Logs `/tmp/engine-oracle.48qeZT` |

Candidate follow-up `96b3cd6d5884f142f6c3cb084ec0a570ef4839e5` removes React's resolved allowance and
updates the remaining Python-docs explanation. The GitHub and Python-docs VM display lists both still
contain only `!exception array length exceeds what this runtime can allocate (65534 elements)`;
their 6,708 and 84,064 allowances remain unchanged. The full Python-docs comparison therefore cannot
measure the rounding improvement hidden behind that capacity failure. No allowance was raised.

Final candidate HEAD is `96b3cd6d5884f142f6c3cb084ec0a570ef4839e5`, with a clean worktree. The only
follow-up change to the test merge is the reduced corpus allowlist and its explanations. No compiler or
runtime repairs were needed during verification. Separate representation-table, DOM-stress, stress-4096
and headed checks were not repeated. The language-name script was not rerun: shared compiler/IR and
codegen inputs are unchanged, and no Python was launched.

Verified candidate `96b3cd6d` was merged as `b9b4c3ad`, including the allowance update; sources and
allowances match the verified candidate. This completes the four-branch verification queue. Next:
engine-in-VM step 2 for script-free pages, with remaining array-capacity failures kept explicit.

## Static-document VM continuation

Implementation worktree: `browser-vm-static-codex`, branch `engine-vm-static-codex`, based on
`36d83801` after the four verified integrations. Implementation and focused verification are
recorded here; subsequent full integration gates follow below. This is not a default-engine cutover.

- `VmEntry.documentMain` is the production dispatcher. `VmDocument` owns DOM, stylesheets,
  resource discovery and layout cache; `VmWire` carries lossless drawing operations and host queries.
- FCS module globals are initialized on each entry invocation. Document data instead lives in the
  collector-traced `RuntimeContextLayout.EmbedderStateRoot`; host adapters are installed per entry.
- `Program.captureWorldCheckpoint` / `restoreWorldCheckpoint` preserve the live heap, native side
  tables and indexed managed roots without replacing the navigation base image. A document owns
  its world; checkpoints are taken on world switches, not ordinary frames. Temporary managed-root
  scopes must end before switching.
- The shell owns buffers and numeric image handles, never a VM document's managed DOM/layout mirror.
  Its real font/image services answer byte-chain queries without re-entering JIT code.
- Script-bearing pages and unavailable/stale engine images use an explicit logged .NET fallback.
  There is no scripts-off flag, JS-in-VM DOM driver, or interaction-stage claim. `srcdoc` iframes
  currently take an explicit unsupported-content fallback rather than losing their content.

Checks so far: fresh .NET compilation and standalone binary-wire smoke passed (drawing payloads,
image handles, exact IEEE bits, strings longer than 65,534 code units, truncated input and invalid
tags/lengths). Runtime bootstrap initially exposed mismatched inlined context sizes after an
incremental rebuild: the heap used a 1,504-byte prefix while codegen used 1,488. Rebuilding both
the FCS harness and app with `-t:Rebuild` restored consistent offsets and runtime snapshot creation.
The embedder root now occupies the previously unused context tail at offset 1,472; the existing
1,488-byte prefix and all prior field offsets remain unchanged.

Verification exposed additional correctness defects:

- Full GC cleared evacuated object-start bits but retained their card-cover pointers. With
  page-protected evacuation, an empty leading card could consequently scan a forwarding marker as
  a live object. The collector now clears both maps. World-checkpoint tests pass with
  `JS_GC_STRESS=16384 JS_GC_POISON=2 JS_GC_VERIFY=1`.
- The typed front-end invoked an under-applied record-field function with missing arguments.
  Native fault bytes mapped to `VmWire.writeString`, reached through `DocumentRuntime.resolve`;
  the supposed string was the caller's code address. Unknown function values now dispatch by
  physical closure arity, not merely the flattened arrow type. This also preserves effects in a
  unary closure that returns another closure. The callee and all arguments belonging to one FCS
  Application are evaluated once before dispatch, matching the measured .NET order; separate
  partial applications remain separate evaluation boundaries.
  The initial dispatch expanded every argument partition: a 12-argument callback produced 4,095
  indirect-call sites and the image build hit its enforced 2 GiB cap (`Result=oom-kill`, no swap).
  Dispatch now shares direct suffix helpers instead, with polynomial code growth and no runtime
  argument arrays. Reference-shaped helper parameters use the existing root-use marker so a late
  argument survives collections in earlier stages; raw scalar parameters are not marked as roots.
- A typed F# list parameter could survive a collecting allocation only in an untraced saved
  register, before its first list read. Trap-mode bytes identified `CssParser.parseComponentValues`:
  its `tokens` parameter was restored from a stale saved register. Specialized functions and local
  lambdas now mark reference-shaped parameters with the same root-use hint; raw scalars remain
  unmarked. The focused regression allocates before reading dynamically created list/string
  arguments in both kinds of function.
- Recursive iframe preparation exposed a mixed direct/closure calling-convention bug in
  `CoreToCFG`: a closure entry was lambda-lifted because it also had direct callers. Its indirect
  caller supplied four arguments while the entry read 27, so the HTML tokenizer's captured
  module sets became stack garbage and lookup spun. Native caller/heap samples and a
  transport-free `VmDocument.create` probe established the mismatch. Closure entries now retain
  environment-based captures; escaping siblings share the same extra-capture layout so their
  direct calls can still reuse a shared environment.

Focused managed/typed sweep results (1,000 iterations unless noted):

| Row | Matching checksum | Verified modes |
|---|---:|---|
| `partial-record-field` | 111111000 | ordinary |
| `physical-arity-record-field` | 125687108868 | ordinary; stress 16384, poison 1, verifier 1 |
| `twelve-arg-record-field` | 623354000 | stress 16384 and 65536, poison 1, verifier 1 |
| `function-arg-list-before-read` (200 iterations) | 28057800 | ordinary; stress 65536, poison 1 |
| `render:vmNestedIframeBench` (1 iteration) | 2395555866153740951 | ordinary; actual iframe URL/cache, body text/style and DOM structure |

Shared-runtime checks after the collector repair: baseline conformance 841 pass / 43 xfail, the
same under the established stress-16384 settings, HL 424 pass / 455 xfail / 5 skipped, and JS runtime
436/438 (the two existing named-write IC-counter failures only). Both conformance tiers finish with
zero accessor-setter overflow entries. An initial ad-hoc stress run hit the normal five-second
per-script timeout; the successful run used the gate's world resets, 300-second execution limit and
verifier interval 16.

After the closure-entry repair, the iframe, physical-arity, twelve-argument and
allocation-before-list-read rows passed again; the latter two also passed their automatic
stress-65536 runs. The rebuilt CPS suite exited successfully with no failures.

The final 16-thunk production image built in 550 seconds at the same 2 GiB cap and passed its
10-operation .NET oracle before publication. Both conformance tiers passed again at 841/43 and
424/455/5, with zero unexpected results and zero accessor-setter overflow entries. The production
lifecycle check passed ordinarily and at stress 16384 with verifier 1 under both poisoning and
page-protected evacuation: resize, document/world switching, full collection, retained .NET JS
state, executable-content refusal, inert content and disposal.

An unusable engine image now disables automatic snapshot publication during .NET fallback.
Otherwise cold browser-installer compilation could overwrite the engine image with a newer
runtime-only image. The invalid-header fallback executed its script and completed rendering
without an explicit save override; the engine image SHA-256 was unchanged before/after.
Missing-image fallback also rendered successfully in the earlier focused check.

The HTTP fixture exercised redirected HTML and stylesheet URLs, relative imports/webfonts and an
iframe. Requests reached the redirected bases, the font registered/applied, and the VM screenshot
showed styled text and iframe content. It also exposed a pre-existing shared transport limitation:
an HTTP PNG served with `Cache-Control: no-store` remained a placeholder in both VM and .NET
screenshots. `HttpFetch.fetchToFile` returns the cache data path even when the response was not
persisted. This is not repaired or counted as successful image rendering by this continuation.
With the PNG cacheable (other resources still `no-store`), the HTTP VM frame visibly rendered the
red bitmap, imported blue border, applied webfont and green iframe content.

The final aggregate check retained all baselines: sim 320/320, chrome 55/55, DOM fixtures 10/13,
storage 44/44 and JS runtime 436/438. Its exit 1 consists only of the three established DOM-surface
failures and two named-write IC-counter failures. No full FCS sweep or full oracle corpus gate was
rerun for this feature branch.

Headed Xvfb verification showed the decoded red image, imported CSS, real font metrics and green
iframe content. Zoom 1 → 2 changed the blue flex panel to the media-query's orange block layout;
scrolling clamped to 132.67234375 and visibly moved the document. Navigation to a script-bearing
page visibly executed the script through .NET fallback, and navigation back restored the VM page.
Inspected screenshots: `/tmp/vm-static-headed-{1x,2x,scroll,fallback,return}.png`.
The browser is left running under a one-hour, 1 GiB/no-swap limit; temporary diagnostic scripts
are removed, while its local HTML/CSS fixtures remain available.

All builds and probes are serial background `tools/heavy.sh` jobs, capped at 2 GiB with swap disabled.
Every `dotnet build` also uses `-m:1`: the production image build exceeded the cap with parallel
MSBuild, then completed within the same cap with serial MSBuild.
No Python, memory-cap increases, swap allowance, stale-image overrides or disabled bootstrap collection guard.

## Static-world integration candidate

Candidate `a6ae39a10b36325c28ad0c637977419f05a7504a` is a clean test merge of feature
`4e2d1ccc` onto master `36d83801`, in `browser-verify-codex-vm-static`.

The first oracle build stopped because the clean worktree lacked the FCS harness's restore assets.
A restoring serial harness build succeeded. The subsequent nested engine image build hit its
2 GiB cgroup cap during document-dispatch code generation: systemd recorded `oom-kill`,
`MemoryPeak=2147483648`, `MemorySwapMax=0`. No tests were run against either failed build.
The existing atomic image producer then succeeded outside the resident MSBuild process at the same
cap: runtime/installers 36.9 seconds, FCS engine 555.6 seconds, 16 thunks, and matching 10-op
self-test before publication. The normal oracle gate subsequently built successfully and passed:
82/82 simulation cases and all seven corpus cases within unchanged allowances. BBC, Lobsters, MDN,
React and Wikipedia had zero differing operations; GitHub and Python docs retained their existing
array-capacity refusals. Logs: `/tmp/engine-oracle.jjs0yU`. No limit or publication checks were bypassed.

The full FCS sweep completed serially at 2 GiB/no swap in 2,186 seconds:
212 rows, 210 green, two refusals, zero wrong answers. Besides the known `Regex.Replace` refusal,
`textlayout-segments0-count` newly failed with "not a named type"; this blocks integration despite
the sweep script's zero exit status.

The diagnostic stack identifies `tryApplyUnknownFunctionValue` querying the erased generic callee's
type before checking its already-known exact physical arity. Saturated local calls now take that
existing direct-call path before shape inspection; unknown closure values still dispatch by
physical metadata. The existing text-layout row is the regression check.
The rebuilt harness passes that row again (managed/typed checksum 500) and retains the unknown
physical-arity regression's checksum 125687108868. No new test or expectation change was needed.

Repair `fc2100e2` is included in candidate `1190da55c24b2af16e07c82064fa5de572f215a8`.
A fresh harness build and the complete sweep passed on that candidate: 212 rows, 211 green,
one established `Regex.Replace` refusal, zero wrong answers, including automatic stress rows.
Build plus sweep took 2,127 seconds at 2 GiB/no swap.

The repaired candidate's app/runtime build and separately invoked engine producer passed at the
same cap; its published image again matched the 10-op .NET self-test. The normal oracle gate then
passed 82/82 sim cases and all seven corpus cases at unchanged allowances
(`/tmp/engine-oracle.0B5Rv7`). The new image's lifecycle check also passed at
`JS_GC_STRESS=16384 JS_GC_POISON=2 JS_GC_VERIFY=1`, including document switching, full GC,
retained managed JS state, refusal handling and disposal.

These complete the outstanding sweep/oracle gates for this source candidate. The earlier
conformance, aggregate, CPS, poison-mode and headed results above remain separately identified;
they were not rerun wholesale for the exact-arity guard repair. The headed process has since
reached its one-hour deadline and exited normally through the supervisor's timeout.

## VM-owned interaction

The retained document now owns hit testing, hovered/active ancestors, focus, drag selection and
fragment targeting. `VmWire.InputEvent` carries pointer movement/down/up/leave, blur, focus keys,
copy and link queries through the existing byte-chain dispatch. The shell converts physical
window coordinates to viewport CSS coordinates and applies returned navigation, scroll and
clipboard requests. It does not create a managed DOM/layout mirror.

Tab and Shift+Tab honor positive `tabindex` before DOM order, exclude hidden/disabled nodes,
and retain negative-tabindex click focus. Enter activates focused links. A text drag suppresses
link activation; copy extracts the selected source text through ancestor containers. Selection
painting accounts for split layout fragments. Hit testing accounts for fixed positioning,
transforms, stacking order and rectangular overflow clips.

Verification exposed two persistence/geometry defects:

- Module initialization restarts the layout-pass counter on each VM dispatch. Retaining dirty
  cache entries without their epoch made them look newly computed, so hover/focus styles did
  not repaint. `VmDocument` now saves and restores the epoch with its layout cache.
- Global nearest-text distance could choose an unrelated fixed-position link while the pointer
  remained in another link's blank area. Drag caret selection now prefers text descended from
  the hit element before falling back to the global nearest candidate.

The newly reached selection extraction path also used F# string-slice syntax unsupported by
the typed front end; equivalent `Substring` operations keep the engine source shared with .NET.
Clipboard output uses the shell's existing process-local clipboard. Rounded hit clips,
per-element scrolling, editable controls and JavaScript event dispatch remain outside this slice.
The shared cascade currently ignores custom `transform-origin` and always uses the center.
The transformed-hit regression uses the CSS default center, matching both paint and hit geometry;
custom origins remain an existing renderer defect, not a completed feature.

Image production stays outside MSBuild, serially under `tools/heavy.sh -m 2`, with
`DOTNET_GCHeapHardLimit=0x50000000` (1.25 GiB managed heap). The default managed-heap sizing hit
the 2 GiB cgroup limit during code generation, with zero swapped pages; a 1 GiB managed cap
instead threw `OutOfMemoryException`. The 1.25 GiB setting produced the full image and passed
its 10-operation .NET oracle self-test without increasing the outer limit.

The app build, typed semantic-boundary check and fresh 16-thunk image passed. The expanded
`--engine-vm-lifecycle-test` passed normally and with
`JS_GC_STRESS=16384 JS_GC_POISON=2 JS_GC_VERIFY=1`: VM/.NET frame parity, resize, document
switching, managed JS preservation, refusal/disposal, hover/focus/active repaint, forward/reverse
focus order, link release/cancellation, selected text, transformed/fixed/scrolled hits and fragment
scrolling. Focus and selected text survive a world switch and forced full collection.
The final serial build/image/ordinary/trap chain completed in 581 seconds under the 2 GiB cap.
The broader JS conformance, CPS, FCS sweep and corpus oracle gates were not rerun for this slice.

Headed X11 verification used the real shell input path via `browser-ctl.fsx` pointer/key commands.
Inspected `/tmp/vm-interaction-hover.png`, `-focus.png`, `-selection.png`, `-fragment.png`,
`-fixed-nav.png`, `-zoom.png` and `-zoom-nav.png` (each sharing the `vm-interaction` prefix):
orange hover, green keyboard focus, highlighted text with no drag navigation, keyboard fragment
scrolling, fixed-link hover/navigation after scrolling, and pointer navigation at 125% zoom.
The fragment request correctly clamps to scroll 694 for the fixture's viewport; navigation reaches
`/fixed` and `/next`. The browser was returned to the fixture at 100% zoom and left running
(PID 3267210) under a one-hour/2 GiB/no-swap limit. Temporary diagnostic scripts were removed.

Next: same-world JavaScript and direct access to the VM-owned DOM. Remove the managed DOM
command/handle path for VM pages rather than porting that bridge. Script-bearing pages still
take the explicit .NET fallback until that cutover is implemented and verified.

## Same-world image diagnostic memory repair

After the 32-bit conversion rooting repair, image generation emitted the document's
33,695,692 code bytes but hit the 1.25 GiB managed cap in `maskNativeAddresses`:
the diagnostic hash cloned the entire code array. The process exited 134 after
10m50s, peak RSS 2,044,496 KiB, zero swap. No lifecycle checks ran on that failed image.

The hash now streams unchanged ranges and eight zero bytes for each masked immediate,
without copying the code buffer. A throwaway probe compared the actual compiled helper
against the previous algorithm over 853 boundary/random inputs and checked input
preservation; all passed. App and FCS compiler builds pass. The full 17-thunk image
then published successfully and matched the 10-op .NET self-test in 13m11s, with
zero swap under the unchanged caps. Both the normal and stress-16384/trap/verifier
production lifecycle and interaction checks pass.

## Same-world DOM cutover verification

VM pages now share the renderer's mutable nodes directly with JavaScript; typed DOM
operations and JS callbacks execute in the same document world. Managed handles and
mutation commands are not the VM DOM path. The .NET engine remains the default/oracle.

The full lifecycle verifies parser-prefix visibility, shared identity/prototypes,
reentrant inline scripts and lexical state, synchronous geometry, mutation observers,
errors and continuation, event cancellation and rendering, script ordering, timers,
navigation replacement, world switching and disposal. It passes normally and with
`JS_GC_STRESS=16384 JS_GC_POISON=2 JS_GC_VERIFY=1`.
The separately produced `.heap4.snap` also passes its .NET self-test and that complete
stressed lifecycle with `JS_HEAP_SIZE_MB=4`; its build took 11m16s with zero swap.

Headed verification used actual pointer down/up input on
`file:///tmp/browser-shared-dom-proof.html`. The blue 120 px node became green and
240 px wide, with updated text and two style mutation records. Both screenshots retain
true node identity, synchronous reentry and HTMLElement identity:
`/tmp/browser-shared-dom-before.png`, `/tmp/browser-shared-dom-after.png`.
That headed process subsequently reached its one-hour limit and exited. Its proof used
a 1 GiB/no-swap cap, with serial, separately capped control clients.

The next ownership move was section 6's VM timer selection and compiled document driver,
verified below. The DOM cutover alone did not move scheduling.

## Compiled script entry verification

The protected current-stack adapter now supports page scripts and resolved module
graphs. Resolution precedes the execution deadline; compilation, execution and the
top-level microtask checkpoint remain within the owned deadline. Nested classic
scripts do not introduce a checkpoint. Completion values and original exceptions
remain rooted while checkpoint jobs execute and collect.

The new module regression exposed an existing baseline bug: root-program return
jumps were never patched. The synthesized module namespace return fell through to
the default undefined completion, although module side effects ran correctly.
`BaselineV4` now patches those jumps to the root epilogue, using the function-body
stack-cache convention. Programs without return patches retain their existing exit.

The complete `test-cps` runner passes, including module exports surviving nested
checkpoint GC, caller roots, dependency order, failure checkpoints and nested deadline
cleanup. App compilation and these checks used serial 1 GiB/no-swap jobs with a
640 MiB managed heap limit while the earlier headed proof remained running.
Production image/lifecycle and headed verification of this entry and the compiled
document driver are recorded below.

## VM timer selection verification

Timer deadlines, callback selection and active-ID bookkeeping now live in the VM;
the native host receives only count/deadline hints for waking the browser.
The deterministic selection regression exposed deadlines truncated to the tagged
integer range. Milliseconds now use canonical JS numbers in traced state and raw
64-bit scalar transport for the host clock and wake hints. Small exact integers
remain immediate values; larger deadlines survive without truncation.

The 14-case timer/microtask suite passes, including a deadline of 805306362 ms,
repeat self-cancellation, kind priority, cursor wrap, inherited numeric-property
isolation, argument retention across collection, exception recovery and microtask
ordering. App and typed compiler builds pass. Checks ran serially with a
2 GiB/no-swap cap and 1.25 GiB managed heap limit.

## Dynamic accessors exposed by the compiled driver

The first driver image built in 11m38s: 18 thunks, 66734887 bytes, static self-test
matching the .NET oracle's 10 operations. Its lifecycle reached the viewport check
and failed: `innerWidth` returned the stored getter function instead of 800.
Directly invoking its descriptor getter returned 800; named, computed and global
reads all returned the function. This was a generic dynamic-map accessor bug,
not a viewport dispatch bug.

Raw descriptor lookup remains raw. `objDynMapRead` handles observable dynamic reads
through the existing accessor sentinel and preserves the original receiver.
Baseline cache hits check the current bucket's descriptor flags, including after
data/accessor transitions and when a site alternates receivers. Runtime computed
caches do the same. HL computed reads and writes now consume accessor sentinels
through runtime helpers; their root/result facts belong to the JavaScript pack.

Six new contracts match Node and pass on baseline, HL, and baseline with
`JS_GC_STRESS=16384 JS_GC_POISON=2 JS_GC_VERIFY=1`. The focused existing-HL check
identified six obsolete xfails; removing those marks gives 12/12 for the new and
promoted cases, including 293 minor collections and zero accessor-setter overflow
entries. Other HL limitations, including named setter writes, remain.
The repaired production image has 18 thunks and 66738388 bytes; its static self-test
matches the .NET oracle's 10 operations. The complete lifecycle and interaction checks
pass normally, with `JS_GC_STRESS=16384 JS_GC_POISON=2 JS_GC_VERIFY=1`, and with those
same stress settings on a separately built 4 MiB heap image. Both images were built
without stress; heap geometry has its own snapshot filename and key.

The headed production browser also passes the real pointer-input proof: the original
blue 120 px node becomes green and 240 px wide, with two mutation records and identity,
HTMLElement identity and synchronous nested execution still true. Screenshots:
`/tmp/browser-vm-driver-before.png` and `/tmp/browser-vm-driver-after.png`.
PID 925549 was left running and subsequently reached its one-hour/1 GiB cap. Control
clients used separate serial 1 GiB caps; Xvfb disabled TCP and used local access without authentication.

Next: recorded clock/resource/input scenarios for the compiled driver, then section 7's
interactive measurements and process containment. The current production checks use
the native clock and real local resource transport; they are not yet deterministic
driver replay. .NET remains the default/oracle. Module live bindings remain unsupported.

## Deterministic driver input continuation

The current slice supplies explicit recorded inputs to the production document driver:
a per-document monotonic clock, immutable resource bytes, and controlled asynchronous
deliveries. The existing HTTP trace is not sufficient for this proof: it uses global
occurrence counters and first-GET/synthetic fallbacks, and does not record delivery
time or effective redirect URLs. Its cache format is not being replaced.

`App.EngineVmInputs.ReplayInputs` owns native input data only, never JS callbacks or
timer selection. Bridge world switches preserve its clock epoch; replacement cancels
pending deliveries without reusing request IDs. Explicit completion publishes readiness
before returning, without relying on Task continuation scheduling. Native fetch completions
also enter a per-world ready-ID queue instead of being rediscovered in dictionary order.
Recorded script/module/fetch/font/image bytes use the existing execution and decoding
paths, with no live-network fallback on a missing recording. Script watchdogs remain real-time.

The production document API exposes its existing wake-delay hint alongside frame
readiness, window commands and display output. `--engine-vm-replay-test` supplies
multi-frame scenarios for parser/resource order, equal deadlines and checkpoints,
callback failures, actual input/rendering, navigation cancellation and world isolation,
then repeats the sequence from fresh worlds. This is explicit input replay, not general
capture of JavaScript entropy, WebSockets or media.

App and typed-compiler builds pass. Production-image replay and native-clock lifecycle
checks now pass normally and with `JS_GC_STRESS=16384 JS_GC_POISON=2 JS_GC_VERIFY=1`.
The native network suite exposed two incorrect test completion counters (six/nine
expected completions for three actual tasks); those are repaired. Its sole remaining
failure is the absent `TextDecoder`: a diagnostic confirmed that it is undefined while
the five non-decoder host-chain cases complete successfully. Terminal rejection handlers
now report the four decoder errors instead of leaving the aggregate report pending.

The native input smoke proof passes: synchronous readiness, explicit arrival order,
failure/cancellation, non-reused IDs, wide monotonic clocks and exact resource lookup.
The first rebuilt 18-thunk image (66738388 bytes) matched the 10-operation .NET self-test,
but replay exposed a world-isolation failure. A timer in world A fired after world B
had compiled, and its `events` binding resolved to undefined. This was not clock truncation.

Baseline global-binding ICs were shared process-wide by name; compiling B overwrote a
slot's permanent-name-string offset still used by A's compiled callbacks. World restore
invalidated shape payloads but preserved that overwritten metadata. Invalidation now
clears the sharing map so existing code retains its own slots. The replay scenario is
the regression contract. The isolated checkpoint callback/read/write smoke proof and
the existing `--world-checkpoint-test` pass. Image replay additionally checks red/blue
pixels for different recordings at the same URL across world switches and disposal.

The next image build hit the 1.25 GiB managed ceiling while growing internal jump
fixups in `StructuredAsm.emitWithAddrPatches`. A retry allowing 1.5 GiB managed memory
inside the unchanged 2 GiB/no-swap scope was killed by that cgroup during codegen;
kernel logs identify `CONSTRAINT_MEMCG`, and recent machine-wide memory-stall averages
were zero. Further retries will not raise the total cap. Internal branch/call fixups can
use already-computed final block offsets instead of retaining large patch lists; that
repair and managed compiler-state retention are being addressed before replay resumes.

The immediate-fixup emitter and separated compiler-phase lifetimes build in App,
the typed compiler and test-cps under the same cap. The complete test-cps runner
passes, including internal call/LEA fixups and short/near branch boundaries.
Before/after output hashes are identical: runtime 29 (SHA prefix `665278d0c27d`),
HL 2404 (`370b8eb1bde5`), FCS 174 (`0a6929085822`). The post-change HL behavioral
result and both failing outputs also match the baseline below. The production
image build succeeded in 759 seconds at the original 1.25 GiB managed ceiling
inside the unchanged 2 GiB scope: 18 thunks, 66738388 bytes, .NET oracle match
(10 operations). Production replay/lifecycle verification has resumed.
The normal/stressed replay and lifecycle sequence completed successfully in 371 seconds.
A fresh 4 MiB image build then failed after 448 seconds in
`HighLangOptimize.freeVars`: `ConditionalWeakTable.Container.Resize` exhausted the
managed ceiling while optimizing the second engine entry. No small-heap replay ran on
that attempt. The memoization cache now clears at each optimizer pass exit (including
exceptions), releasing table capacity and analyses of input IR still retained by callers.
All 174 FCS output hashes remain identical. The subsequent 4 MiB image build, .NET
oracle self-test, stressed replay and stressed lifecycle checks pass (580 seconds
combined), under the unchanged 1.25 GiB managed / 2 GiB total / no-swap limits.
The default-heap image was then refreshed with the same compiler repair; its .NET
oracle self-test and production replay pass too (458 seconds combined). Both current
heap configurations have usable images. Diagnostic scripts have been removed.
The output-hash harness now saves a private image during its cold runtime leg and
loads it for each HL case reset, rather than recompiling the runtime for every case.
The pre-change capture completed in 289 seconds: 29 runtime, 2404 HL and 174 FCS
hash rows, with all six FCS benchmark entries completed. Its HL behavioral result
was 435 pass / 449 xfail / 2 fail / 5 skipped (891 total), with zero accessor-setter
overflow entries. The two failures, `array-index-and-property-key-coercion` and
`object-keys-go-through-to-property-key`, precede the compiler-memory changes;
their cause is not yet established. Hash equivalence must not be reported as a
green conformance gate.

## Concrete work after replay verification

Interactive measurement is now implemented and verified on the recorded workload below.
Process containment remains the next increment.

### Comparable interactive measurements

Use the production document APIs, not the static oracle's timings. `Document.TryCreate`
includes startup work that timing `Tick` alone omits; repeated unchanged ticks repaint
cached layout rather than exercise relayout. The existing `--engine-diff` legs also time
different boundaries, so their ratios cannot establish the interactive cutover target.

1. Add a measurement entry inside `BrowserApp.fs`, where the real .NET load, input,
   update and paint operations are accessible. Keep each engine in a separate fresh
   process and reject VM fallback in measurement mode.
2. Give both legs identical source, resources, viewports and event/delivery sequences.
   Reuse `ReplayInputs`; route managed script/CSS/font/image paths and the animation clock
   through the same recorded inputs. Do not substitute `VmDocument` called on .NET
   for the default browser lifecycle or use the static oracle's fake resource services.
3. Separate process startup, open-to-first-frame, resource-ready frame, alternating-width
   relayout, actual input-to-frame and cached repaint. Time the production transport too.
   Canonicalize and compare each checkpoint's display output and shell effects outside
   the timed region. Image dimensions in canonical output do not prove pixel equality.
4. Report individual samples, tails and VM/.NET ratios. Existing managed allocation
   counters and VM pause logs provide useful data; the modeled census is not measured
   VM live memory. VM allocation totals, workload survival denominators and peak live
   memory still need accurate instrumentation. Detect the pause log's 4096-record limit.
5. Set explicit interactive tail limits against the frame budget before judging readiness,
   alongside the existing 1.25x first-frame/relayout target. Correct output is prerequisite;
   matching a small fixture is not a broad cutover result.

Implemented entry: `--engine-interactive-measure <output-directory>`. It runs fresh,
serial VM/.NET workers on `interactive-panel`, writing bounded logs, JSON checkpoints
and a timing report. All 83 checkpoint pairs match exactly: canonical display, framebuffer
pixel hash, title, content extents, background and ordered shell effects. Each worker
also checks that key, click, timer and fetch steps visibly change the document.

First verified run (milliseconds; one workload, not a cutover corpus):

| Phase | Samples per engine | .NET median | VM median | .NET p95 | VM p95 |
|---|---:|---:|---:|---:|---:|
| Open to first frame | 1 | 1668.797 | 1460.621 | 1668.797 | 1460.621 |
| Cached repaint | 11 | 0.346 | 4.823 | 8.465 | 5.848 |
| Relayout | 20 | 5.555 | 11.562 | 9.190 | 15.790 |
| Input to frame | 40 | 4.703 | 13.728 | 8.232 | 18.567 |
| Timer to frame | 10 | 4.068 | 11.665 | 7.123 | 13.646 |
| Resource ready to frame | 1 | 7.934 | 15.000 | 7.934 | 15.000 |

VM relayout misses the 1.25x median target (2.081x); VM input p95 and maximum
(23.258 ms) exceed the 16.667 ms reference. First-frame has only one sample and
cannot establish a distribution. Allocation figures measure process-wide managed
allocation, not VM heap allocation. Collector counts are deltas; VM allocated bytes,
peak live memory, survival and pause distributions remain unmeasured.
Evidence: `/tmp/engine-interactive-measure-first/interactive-panel-7a4edc84b2514f9d9c53db7a514a6856.report.txt`.

The workload exposed three production managed-path defects, now repaired:
visible overflow was painted but unhittable; pointer press activated clicks before
matching release; timer/fetch thin-DOM mutations did not notify the repaint path.
The focused pointer regression covers paired/unpaired release, release outside,
pointer leave and overflow clipping. Headed X11 proof under Xvfb confirms unchanged
content on press, click activation on release and a timer-driven green/widened panel
without another input. Screenshots: `/tmp/interactive-{before,down,up}.png`.
App and typed-front-end builds pass; a fresh 18-thunk image matches the .NET static
oracle before the interactive comparison. All verification stayed serial under the
2 GiB/no-swap cap.

### Document process containment

Contain at `EngineVm.Document`, not at individual DOM operations. The child owns the
complete VM world and driver; the parent keeps tabs/history/chrome, window/GPU work and
native resource services. DOM calls remain within the child, not a new cross-process
JS-to-DOM bridge.

The complete first increment must cover scripted input, resource completion, redraw,
JavaScript document replacement, navigation and teardown. Forwarding the existing
dispatch tags alone is insufficient: wake hints, ordered window commands, diagnostics
and runtime installation currently include direct managed calls.

Reuse serialized frame bytes, not `Frame.Ops` or boxed framebuffers. `SharedMemory`'s
buffer-chain registries are process-local despite their name; cross-process transport
needs explicit bytes, session-scoped resource IDs and ownership transfer. The parent
must service native queries while a document call is outstanding without blocking the
UI or re-entering that document.

The worker supervisor and native-service backend are integrated into headed, browse and
measurement paths. A bounded per-tab coordinator queues document calls and applies results
on the UI driver; generation changes invalidate stale completions. Pointer motion can
coalesce, but result-dependent input and screenshot controls await their ordered completion.
Frame barriers follow legitimate navigation without replaying input. Framing is bounded to
16 MiB, with session/request correlation, startup and request deadlines, EOF/crash handling
and bounded close followed by termination. Native service owners cancel resource work and
release sockets, RTC and media on teardown or JavaScript document replacement.

Prerequisite checks pass in the actual application: HTTP body cancellation, cache-aware resource
body cancellation, independent media ownership, RTC event ownership/overflow and independent
WebSocket fragmentation/send/close/disposal. The socket check previously failed under FSI with
a TaskBuilder method mismatch; the application check passes. Strict snapshot mode rejects a
corrupt image before runtime compilation. All checks ran serially at 2 GiB total/no swap.

The refreshed typed image builds with 18 thunks (66,740,264 bytes) and matches the .NET
oracle's ten operations. Actual worker checks pass for fetch completion, input/display,
deterministic timers, crash isolation, nonterminating-script deadline, fresh-session recovery,
console rollover and graceful close. Integration repaired three additional boundary defects:
replay fetch requests now carry the materialized request rather than a diagnostic string;
worker console output is collected rather than flushed past the document's diagnostics;
pointer targets are retained before handlers can detach their original text nodes.
Shell JavaScript URLs now use the existing worker operation rather than file navigation.

All 83 interactive checkpoints match .NET through the actual contained browser path,
including display output, framebuffer pixels and shell effects. Allocation reports separate
parent and child managed bytes; neither is a measurement of VM heap allocation.

Actual headed checks under Xvfb verify press/release, fetch completion and autonomous
timer-driven green/widened output (`/tmp/vm-ui-headed-{before,down,up}.png`).
JavaScript string replacement preserves the URL, cancels the old world's outstanding fetch
(started=1, cancelled=1, completed=0), and renders the replacement
(`/tmp/vm-ui-headed-replaced.png`). A background tab navigates without changing the active
tab's URL. After submitting a nonterminating script, the shell answers a URL request in
16.935 ms and accepts fresh navigation in 76.199 ms; the fresh worker renders successfully
(`/tmp/vm-ui-headed-recovered.png`). These individual timings are observations, not a
latency distribution. Headless control click, screenshot and acknowledged exit pass too;
non-control browse with `--wait 0 --click 20,20` produces the clicked output.

The contained measurement uses prepared runtime images on both sides:

| Operation | .NET ms | VM ms |
|---|---:|---:|
| Open | 1673.038 | 2624.598 |
| Relayout median | 4.959 | 25.872 |
| Input p95 | 9.066 | 48.923 |
| Cached repaint median | 0.321 | 12.096 |

VM relayout is 5.217x .NET; input p95 exceeds the 16.667 ms reference. VM remains opt-in.
Next, attribute time and allocation to worker execution, native-service exchanges, frame
transport and UI application using this same workload before choosing an optimization.
Preserve checkpoint equivalence, cancellation, ordered input and failure recovery while
reducing the measured costs; do not replace whole-document ownership with a DOM bridge.

All checks ran serially under the 2 GiB/no-swap cap. Process isolation is not an OS sandbox;
filesystem/network authority, native-service validation and global resource quotas remain
separate requirements. No full-suite or default-engine readiness claim follows from this
focused verification.


### Contained cost attribution (2026-11-17)

Attribution only; nothing was optimized. `--engine-interactive-measure` now splits every
sample's elapsed time into buckets (`app/src/EngineAttribution.fs`) and prints a per-category
table after the phase distributions. The buckets are Stopwatch intervals. They are always on and
cheap: a timestamp pair per interval, plus four local host-query marks per VM frame. Parent and
worker timestamps compare directly because Stopwatch reads CLOCK_MONOTONIC on Linux. The worker
returns its timing record after the existing snapshot (`EngineDocumentProtocol.Timing`); no new
channel was added. VM-internal marks are a host query, tag 200, that `EngineVmHost.query` answers
in the child without a round trip: `engine/vm/VmEntry.fs` marks entry, after resources, after
layout, after paint, after serialization, and for input after layout and after dispatch. Groups:

1. worker execution, excluding native round trips (`worker.*`);
2. child-measured native-service round trips, by operation (`native.*`);
3. transport: request and response framing, pipe and handoffs (`transport.*`);
4. parent/UI: coordinator handoffs, decoding, driver actions, harness polling
   (`coord.* parent.* ui.* harness.*`);
5. for the .NET leg, in-process style/layout, paint, translate and JS (`dotnet.*`).

Groups 1-5 plus `unaccounted` sum to each sample's elapsed time. `detail.*` rows are nested and
not summed. Neither leg rasterizes inside the timed region: the framebuffer checkpoint is
computed outside it. "Raster" is therefore zero for both legs, and display-list translation is
reported as `dotnet.translate` and `detail.ui.translate`.

Final build, two runs (medians in ms, run 6 / run 7). All 83 checkpoints match in every run:

| Bucket | Relayout VM | Relayout .NET | Input VM | Input .NET | Cached repaint VM | Cached repaint .NET |
|---|---:|---:|---:|---:|---:|---:|
| 1 worker execution | 17.12 / 12.63 | – | 22.79 / 20.51 | – | 6.83 / 5.01 | – |
| ...VM entry (per call) | 3.93 / 3.14 | – | 11.03 / 8.83 (3 calls) | – | 4.29 / 2.98 | – |
| ...style + layout (excl. native) | 8.08 / 6.78 | 5.98 / 5.21 | 6.43 / 5.70 (2 frames) | 4.01 / 4.13 | 0.02 / 0.01 | – |
| ...paint (excl. native) | 1.40 / 1.09 | 0.41 / 0.36 | 2.63 / 2.61 (2 frames) | 0.42 / 0.37 | 1.37 / 1.10 | 0.37 / 0.33 |
| ...serialize + commit | 0.22 / 0.18 | 0.02 / 0.01 (translate) | 0.42 / 0.38 | 0.02 / 0.01 | 0.25 / 0.16 | 0.01 / 0.01 |
| ...input dispatch (JS) | – | – | 0.32 / 0.30 | JS 0.81 / 0.67 (mean) | – | – |
| ...host-query marshal | 0.89 / 0.67 | – | 0.96 / 0.96 | – | 0.36 / 0.26 | – |
| 2 native round trips | 13.47 / 11.92 (56 calls) | – | 14.88 / 12.57 (~70 calls) | – | 5.36 / 3.82 (22 calls) | – |
| ...of which measure-text | 9.43 / 8.06 (39.7 calls) | – | 8.03 / 7.77 (41.6) | – | 2.93 / 2.03 (10.1) | – |
| ...parent handler time | 2.05 / 1.53 | – | 2.19 / 2.04 | – | 0.84 / 0.59 | – |
| 3 transport | 0.34 / 0.27 | – | 1.01 / 1.04 | – | 0.25 / 0.26 | – |
| 4 parent/UI | 3.66 / 3.80 | – | 5.20 / 5.61 | – | 4.01 / 3.89 | – |
| ...driver hops (Sleep(1) polling) | 3.60 / 3.55 (4 hops) | – | 4.47 / 4.90 (6 hops) | – | 3.43 / 3.72 (4 hops) | – |
| 5 .NET in-process engine | – | 6.49 / 5.59 | – | 5.92 / 5.56 | – | 0.39 / 0.34 |
| unaccounted | 0.19 / 0.17 | 0.00 / 0.00 | 0.31 / 0.28 | 0.02 / 0.02 | 0.20 / 0.15 | 0.00 / 0.00 |
| elapsed | 34.63 / 27.87 | 6.49 / 5.60 | 44.64 / 40.65 | 6.15 / 5.57 | 16.29 / 14.29 | 0.39 / 0.34 |

Sub-rows are bucket medians; they need not sum exactly to their group's median.
"Driver hops" is `coord.driver-wait` + `coord.completion-wait` + `coord.frame-completion-wait`.
Transport carries about 3 KB per frame response and 81 bytes per frame request. Input payloads
are of a similar size.

Dominant buckets: relayout is worker execution (about 45-50%), with native round trips close
behind (about 38-43%). Input is worker execution (about 50%): three VM calls and two full frames
per input. Cached repaint is split between worker (VM entry plus a full repaint), native (22 text
queries during paint) and parent/UI (driver polling hops). .NET only repaints its cached layout
there (0.35 ms).

Open (one sample): the VM takes 3.0-3.2 s. The document worker's start, from spawn through
image load to ready (`parent.worker-start`), takes 1.87-1.97 s. The parent's `configureVm`
image validation takes 0.48-0.50 s. Worker execution takes 0.30-0.40 s (script turns 0.15-0.17 s)
and native round trips 0.23-0.25 s (63 measure-text 0.13-0.14 s, font face 0.04 s); about 50 ms
is unaccounted. .NET open takes 1.94-1.96 s: style/layout 0.35-0.36 s, and 1.54 s unaccounted, of
which `loadDocumentContent` (parse and script, not split; `detail.load-document`) is 1.07-1.11 s.

Run-to-run noise over six runs with the final accounting (runs 2-7; runs 6 and 7 add the
VM-entry mark). VM medians: relayout 27.9-34.6, input 39.2-44.8, cached repaint 13.6-17.2.
.NET medians: relayout 5.6-6.5, input 4.9-6.4, cached repaint 0.34-0.39. VM relayout groups:
worker 12.6-17.1, native 10.3-13.5, parent/UI 3.7-4.0, transport 0.26-0.34. The p95 values vary
much more: VM relayout p95 ranges from 36 to 58.

Causes the evidence points at (not fixed; each a hypothesis to test before optimizing):
- VM entry costs 3-4 ms per VM call, before the VM's first statement (`worker.vm.entry`; the
  earlier "resources" segment was entirely this, since `refreshResources` itself takes 0.04 ms).
  `Compile.runWithHeapNamedCore` starts a fresh thread with a 256 MiB stack for every call
  (js/Compile/Compile.fs, `jitExecutionThreadStackSize` and the `Thread` in
  `runWithHeapNamedCore`). That is the likely bulk; the segment also contains session install
  and context resets and was not split further.
- Text metrics are per-call cross-process round trips. About 56 queries per relayout (40
  measure-text) and 22 per unchanged repaint are forwarded to the parent. The parent's handler
  time is about 0.04 ms per call, against about 0.2 ms per round trip, so about 80% of the native
  bucket is IPC and thread wakeups (the parent's Task.Run dispatch is about 0.008 ms per call).
  The same strings are measured again every frame.
- The measurement driver's `waitFor` polls with `Thread.Sleep(1)`. Each driver hop costs about
  1 ms: about 3.6 ms per relayout or repaint and about 4.5-5 ms per input. This is harness
  latency; the headed driver is woken by `WakeDriver` instead, and was not measured.
- `sendVmInputWith` runs `readyVmView`, which requests a full frame, before every input. The
  frame after the input makes two frames per input, and the three VM calls carry three VM entries.
- Framing and pipe time is not a cost (under 0.35 ms per relayout).
- Inference, not measured: the earlier in-process VM relayout (11.6 ms) is about the VM's
  entry + layout + paint here. Containment's increase is about the native round trips (10-13 ms)
  plus the coordinator/driver hops (about 4 ms).

Not measured: VM heap allocation per bucket. Per-segment managed allocation inside a VM call is
meaningless because the marks run on that call's JIT thread. `detail.worker.request-thread-alloc`
counts the worker request thread only. Also not measured: the split of VM entry (thread start
against context setup), VM style against layout, and .NET `loadDocumentContent` (parse against
script). Instrumentation overhead was not measured against an uninstrumented build. Local
host-query marshalling is 12 µs per query, so four marks per frame are an estimated 0.05 ms.

Builds and checks, serial through heavy.sh. Engine image builds use
`-p:EngineSnapshot=true -m:1`. One passed at 2 GiB; one was OOM-killed at 2 GiB during codegen;
the rest passed at 3 GiB. Measurements ran at 3 GiB. `--test` gives sim 328/328, chrome 58/58,
dom-fixture 9/13, storage 44/44 and jsruntime 438/441. These are identical to master 4cff1f89
built and run in the same worktree: the same four fixture and three IC-counter failures. The
CLAUDE.md baseline numbers are stale.

Evidence (report, plus per-engine JSON with buckets per sample, in each directory):
`/tmp/claude-1000/vm-attrib-6/interactive-panel-c064f2eef6e5443da461e0afcf18221d.report.txt`,
`/tmp/claude-1000/vm-attrib-7/interactive-panel-024caf9be51943b4972b3b21ff099cc6.report.txt`;
earlier runs `/tmp/claude-1000/vm-attrib-{2,3,4,5}/`. Run 1 predates the queue-overlap fix and
is superseded.

#### Re-measured after the VM boundary closed (2026-11-18)

Branch `vm-cost-attribution` with master 876259d8 merged (PaintHost gone: text measurement,
shaping and fonts run in the engine; resources cross as completions at settle points; module
initialisation runs as .NET does). Measurement only; nothing was optimized. The attribution was
adapted, not dropped:

- the host-query names are the current tags (`native.query.font-match` 19, `font-face-bytes` 20,
  `font-catalog` 21, `poll-image` 7, media 10-16); tags 3-6 no longer exist;
- the frame marks follow the new frame: `frame.resources` (refreshResources, store install and the
  first `settle`: resource and font completions), `frame.style-layout` and `frame.paint` per render
  round, `frame.settle-round` (a settle that delivered something, then render again) and
  `frame.settle-check` (the last settle and pending check), then `frame.serialize`;
- the VM entry is split by a probe on the JIT thread (`Compile.jitThreadProbe`, measurement only):
  `vm.thread-start` (thread creation until the thread runs), `vm.thunk-init` (from the thread's
  first instruction to `documentMain`'s first statement: the compiled entry's module
  initialisation) and `vm.thread-exit` (the entry's return until `Join` returns);
- every worker segment also carries the process CPU time and minor page faults over it
  (`detail.cpu.*`, getrusage at each mark).

Five runs (runs 2-5 on the final build), all PASS with every sample phase and checkpoint matching.
Medians of the five per-run medians, [min-max of the run medians], ms per sample. The machine was
shared and loaded (load average 6-7 on 10 cores during runs 2-5); run 1 ran at lower load and is the
minimum in nearly every row, and the .NET leg slowed in the same runs, so the spread is load, not
the code:

| Bucket | Relayout VM | Relayout .NET | Input VM | Input .NET | Cached repaint VM | Cached .NET | Timer VM | Timer .NET |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| VM calls per sample | 1 | – | 3 | – | 1 | – | 2 | – |
| thread create + exit | 0.29 [0.24-0.32] | – | 0.83 [0.68-1.04] | – | 0.30 | – | 0.56 | – |
| thunk init (module init) | 4.74 [2.77-5.10] | – | 13.53 [8.35-15.53] | – | 4.22 [2.80-4.78] | – | 8.94 [5.50-10.49] | – |
| resource settle | 0.10 | – | 0.24 | – | 0.09 | – | 0.08 | – |
| style + layout | 7.60 [5.74-8.70] | 5.42 [4.14-7.38] | 6.57 [5.07-7.80] (2 frames) | 4.04 [3.08-4.83] | 0.01 | – | 5.44 | 3.48 |
| paint | 0.44 | 0.24 | 1.28 (2 frames) | 0.23 | 0.56 | 0.22 | 0.42 | 0.23 |
| serialization (+ .NET translate) | 0.16 | 0.02 | 0.38 | 0.02 | 0.16 | 0.01 | 0.22 | 0.02 |
| input dispatch / JS | – | – | 0.39 | 0.37 | – | – | 0.48 (turn) | 0.47 |
| host-query marshal | 0.09 | – | 0.20 | – | 0.06 | – | 0.11 | – |
| native round trips | 0.00 (none) | – | 0.00 (none) | – | 0.00 | – | 1.02 (poll) | – |
| transport | 0.48 [0.31-0.63] | – | 1.74 [0.86-2.15] | – | 0.46 | – | 1.10 | – |
| driver polling (Sleep(1) hops) | 3.59 [3.48-3.75] | – | 4.99 [4.75-5.09] | – | 3.61 | – | 4.84 | – |
| other parent/UI | 0.22 | – | 0.55 | – | 0.21 | – | 0.36 | – |
| unaccounted | 0.21 | 0.02 | 0.35 | 0.04 | 0.21 | 0.01 | 0.31 | 0.03 |
| elapsed | 19.91 [14.06-21.38] | 5.71 [4.44-7.86] | 33.20 [23.26-36.34] | 5.25 [4.65-6.85] | 10.89 [7.87-13.11] | 0.25 | 27.04 [19.90-30.64] | 4.29 |

Before against now (relayout, ms): elapsed 27.9-34.6 then, 14.1-21.4 now (.NET 5.6-6.5 then,
4.4-7.9 now). Native round trips 10.3-13.5 then (40 measure-text per relayout), none now. "VM
entry" 3.1-3.9 then, now split as thread 0.24-0.32 and thunk init 2.8-5.1. Style + layout 6.8-8.1
then, 5.7-8.7 now. Driver hops 3.6 then and now. Input: 39.2-44.8 then, 23.3-36.3 now; its three
VM calls now cost 8.4-15.5 ms of thunk init.

What the new rows show:

- **The VM entry is module initialisation, not the thread.** Thread creation and exit is about
  0.3 ms per call. The thunk-init segment is CPU-bound (process CPU 3.6 ms against 3.3 ms wall per
  relayout in a profiled run, about 12 minor page faults), so it is neither stack page-faulting nor
  waiting. A profile limited to that segment (tools/gcsample, `GCSAMPLE_WINDOW=2002:7`, below; 759
  samples): CSS parser functions 26% (parseDeclaration, tryParseValueComponents,
  parseStyleSheetItem, nextToken, ...), the entry's `<main>` (the module value initialisers
  themselves) 25%, runtime builtins 13% (mostly the string builder), the collector 10%, other
  engine functions 7%, and 18% in the .NET runtime and its JIT. The parse is `engine/VmDocument.fs`
  `let private userAgentSheet = CssParser.parse UserAgentCss.css`: an effectful module value, so the
  front-end's .NET-order initialisation reparses the user-agent sheet at every VM entry (each frame,
  input and turn). Every other module table (named colours, initial values, inherited properties)
  is rebuilt each entry too.
- **Text measurement no longer crosses.** No native round trips remain in relayout, input or
  repaint; the timer's are the network `poll`.
- **Open** (one sample per run; medians): VM 5.53 s, .NET 1.99 s. Of the VM's: parent-side
  worker start (`parent.worker-start`) 2.5 s and `configureVm` 0.6 s (`parent/UI other` 3.0 s);
  `frame.resources` 1.42-1.52 s, of which native round trips are about 0.1 s (13 `font-face-bytes`
  pieces, 5.5 MB). The rest is the VM copying the face bytes one byte per call: `chainBytes`
  reads each byte through `Native.hostBufferByte`, a managed callback
  (`SharedMemory.immutableBufferChainByteAt`, two dictionary lookups and an option allocation per
  byte), and the whole-run profile's top managed function is that accessor. Worker execution
  outside frames is 0.48 s (document drive 0.31 s, script turns 0.14 s), and local host-query
  marshalling 0.12 s.

Ranked by measured cost per relayout / input (median run; the run-1 figure, at lower load, in
parentheses), with the estimated saving of each change:

1. **Module initialisation once per world** instead of once per VM entry (keep the initialised
   module values in the world, as the document state already is): saves the thunk-init row,
   4.7 (2.8) ms per relayout and repaint, 13.5 (8.3) per input, 8.9 (5.5) per timer turn. Most of
   it is the user-agent sheet parse; caching only that sheet in the document state would take most
   of the saving, but every effectful module value has the same problem.
2. **Event-driven driver** instead of `Sleep(1)` polling in the measurement driver: saves
   3.6 ms per relayout and repaint, 5.0 per input and 4.8 per timer turn (about 1 ms per hop). It
   is harness latency: the headed driver is woken by `WakeDriver`, which was not measured.
3. **One frame per input** (`readyVmView` requests a full frame before every input, so an input
   costs three VM calls and two frames): removing the pre-input frame saves a VM call, a paint
   and serialization, a transport round trip and a driver hop, about 7 ms per input now and about
   1.5 ms once 1, 2 and 4 are done.
4. **Style + layout** in the VM against .NET: 7.6 against 5.4 per relayout (1.4x; 1.39x in
   run 1), 6.6 against 4.0 per input (1.6x). After 1, 2 and 4 this is the largest remaining
   gap, followed by transport (0.5-1.7) and paint (0.2-1.0 more than .NET).
5. **Persistent VM thread** (no thread per entry): saves 0.29 ms per relayout, 0.83 per input.
   Small; the earlier finding that blamed the thread for the 3-4 ms entry was wrong.
6. **Open**: bulk copy of host buffers into the VM (a chain read as one block, not one managed
   call per byte) would remove about 1.3-1.4 s of first-frame font loading; the worker start (2.5 s)
   and `configureVm` (0.6 s) are the rest.

With 1, 2 and 5 a relayout would be about 11.3 ms against .NET 5.7 (about 7.5 against 4.4 at run
1's load), about 2x, then mostly style and layout.

**python-docs** (the engine oracle's largest corpus page, `App --engine-diff
~/Dev/engine-corpus/python-docs`, in-process, 84064 ops, 0 differing): VM 1187 s and 1331 s in two
runs, .NET 3.1 s and 2.6 s; peak RSS 0.58 GB. A gcsample profile of the second run (262714 samples
every 5 ms of CPU, 99.6% in JIT code): collector 90% (`gc_collect_minor` 35%, `gc_heap_exhausted`
25%, `gc_copy` 15%, `gc_prefetch_range` 8%, `gc_next_ref` 6%), `str_concat` 8.6% (its copy loop
and its large-allocation path), and everything else, the whole of parse, cascade, layout and paint,
under 1% (about 8-9 s of samples). It is quadratic string building, not layout or module init:
the typed front-end lowers `String.concat` / `String.Join`
(experiments/fcs-renderer/FSharpLayoutCompiler/LayoutIntrinsics.fs, `lowerStringConcatValue`) to
`result <- result + sep + part` per element, and the oracle's `StaticRender.toText` joins every
line of the display list's text form (several megabytes) with it. Each step allocates a
multi-megabyte string in old space, so the old space passes its limit every few steps and each full
collection copies the growing string with everything live. lobsters (4277 ops) is 0.53 s VM against
0.82 s .NET, so the cost grows with the square of the output. A builder-based `String.concat`
(one length pass, one allocation) would bring python-docs to an estimated 10 s, then about 3-4x
.NET. Any engine code that joins long lists with `String.concat` has the same shape.

Measurement-harness changes: `tools/gcsample` writes `/proc/self/maps` (`<out>.maps`, to place
samples in .NET libraries), takes `GCSAMPLE_PID=1` (one profile per process: a run that starts
child processes, or `/usr/bin/time`, otherwise overwrites the file with an empty profile at exit)
and `GCSAMPLE_WINDOW` (samples only between two attribution marks, opened and closed from
`EngineAttribution.Child.mark`). Engine code from the snapshot has no symbols in the run's perf
map; a snapshot build with `JS_PERFMAP=1` writes one, valid in later runs because the code image is
mapped at a fixed address (docs/SHARED-CODE-IMAGE.md). `DOTNET_PerfMapEnabled=1` names managed
frames. ITIMER_PROF samples CPU time at tick granularity, so sample counts are proportions, not
durations.

Evidence: reports and per-engine JSON in `/tmp/claude-1000/attrib2/run{1,2,3,4,5}/`; summaries
by `/tmp/claude-1000/attrib2/scripts/agg.py`; the window profile of thunk init in
`/tmp/claude-1000/attrib2/prof3/`; python-docs `/tmp/claude-1000/attrib2/pydocs.log` and
`pydocs.1225264.rips` (engine symbols `/tmp/claude-1000/attrib2/engine-perf.map`).

Gates on the final build (serial, through heavy.sh): build with `-p:EngineSnapshot=true -m:1`
(engine snapshot self-test matched); `--test` sim 333/333, chrome 58/58, dom-fixture 9/13, storage
44/44, jsruntime 438/441 (master's numbers); `tools/engine-oracle-gate.sh` sim 82 cases 0 failing,
corpus 7 cases 0 failing (python-docs VM 1225 s against .NET 2.7 s, mdn 6.2 s against 2.0 s, react
7.3 s against 3.6 s; bbc, github, lobsters and wikipedia faster in the VM), exit 0.

#### Entry-cost fixes (branch `vm-entry-cost`, 2026-11-18)

The five items ranked above, one commit each, re-measured after each (`--engine-interactive-measure`,
three runs per build, medians of the per-run medians, ms per sample; the machine was shared, load
average 4-13 during the runs, so compare rows within a build rather than elapsed across builds):

| Change | Bucket | Before | After |
|---|---|---:|---:|
| 1. module values live in the world | thunk init per relayout / input / timer turn | 3.18 / 9.42 / 6.54 | 1.32 / 3.54 / 2.73 |
| 2. event-driven measurement and headless drivers | driver polling per relayout / input / timer | 3.61 / 4.84 / 4.86 | 0.09 / 0.16 / 0.16 |
| 3. no frame before an input when the last frame is current | VM calls per input; input elapsed | 3; 17.5 | 2; 12.6 |
| 4. host buffers read with one bulk copy | open: resource settle; open elapsed | 1352; 4893 | 172; 3518 |
| 5. persistent JIT thread for document entries | thread create/exit per relayout / input | 0.29 / 0.75 | 0.12 / 0.20 |

End to end at load 4-5 (baseline build against items 1-4): relayout 15.3 -> 10.7 (.NET 5.7),
input 25.0 -> 12.6 (.NET 4.9), cached repaint 9.3 -> 4.0, timer turn 21.2 -> 13.8, open 4.5 s ->
3.5 s (.NET 1.9 s). Every sample phase and checkpoint matches in every run.

1. **Module state per world.** `compileEntryForSnapshot` lowers with `TypedLower.buildEntryMainWith
   true` (PERSISTENT MODULE STATE in TypedLower.fs): the module record is kept in a traced context
   root (`RuntimeContextLayout.EmbedderModuleRoot`, 1480), initialised at the world's first call
   and published only when every initialiser ran; a stamp in its last slot keeps two entries from
   sharing one. A new world from the image starts without it; checkpoints carry it. Mutable module
   state (the cascade caches, the identity table behind `PhysicalHash`, images awaiting a size)
   now lives across the calls of a document, as across frames in .NET. What remains of "thunk
   init" (about 1.3 ms a call) is the rebuilding of the corpus's closure group (one closure per
   function) at every call and the entry's prologue; keeping the closures in the world as well is
   the next step there. Open question: the identity table only grows (it holds every object ever
   hashed by reference: `inheritedBaseCache` keys, which that cache drops at 20000 entries, stay in
   it) and is rehashed after every collection; a long-lived document needs it weak (collector
   support). Style + layout per relayout measured 5.9 before and 6.3-6.7 after at the same load;
   not explained yet (the profile of the layout window shows CSS variable resolution on top, not
   the identity table).
2. **Drivers.** `waitFor` in the interactive measurement and in headless browse sleep on an event
   set by the awaited task, by `WakeDriver` and by `ReplayInputs.OnRequest`; the headed driver
   already woke through `WakeDriver`.
3. **One frame per input.** `TabState.VmFrameCurrent`: set by a ready frame, cleared when any VM
   operation is queued or the document changes; an input at the committed view with the document
   idle skips `readyVmView`.
4. **Bulk host reads.** `Native.hostBufferByte` is gone: `Native.hostBufferBytes chain offset
   length` allocates the byte[] through the checked allocator and fills it with one managed copy
   (`browser_buffer_copy_bytes`, `SharedMemory.copyImmutableBufferChainTo`); font faces, images,
   fetched text (decoded in 64 KiB pieces), the request reader and the oracle's input use it.
5. **Thread.** `runWithHeapNamedWithoutCheckpoint` runs on one long-lived 256 MiB-stack thread;
   calls with a microtask drain and nested entries keep a thread of their own.

Gates on the final build (serial, through heavy.sh): build with `-p:EngineSnapshot=true -m:1`
(engine snapshot self-test matched); `--test` sim 333/333, chrome 58/58, dom-fixture 9/13, storage
44/44, jsruntime 438/441 (master's numbers); `--suspend-conformance-test` total 891 pass 849 xfail
42; `tools/gc-stress-gate.sh 16384` status 1 with the IC counter tests only (as master);
`--engine-vm-replay-test` and `--engine-vm-lifecycle-test` PASS; `tools/engine-oracle-gate.sh` sim 82
cases and corpus 7 cases 0 failing (python-docs VM 804 s against .NET 2.3 s: the quadratic
`String.concat`, fixed separately), exit 0; headed `--engine=vm https://lobste.rs` rendered and
scrolled (screenshots read back); FCS sweep rows=232 green=231 WRONG=0 (the one loud refusal is
`regex-replace`, `Regex.Replace` unsupported on the typed front-end). `tools/lang-name-gate.py` fails on master already
(BuiltinMetadata JS names 127 against a baseline of 122); this branch adds none.

#### World persistence follow-ups (branch `vm-world-perf`, 2026-11-19)

Four items after module state moved into the world, one commit each, re-measured after each
(`--engine-interactive-measure`, three runs per build, medians of the per-run medians, ms per
sample; load average 5-9 on the shared machine during the runs). Every sample phase and checkpoint
matched in every run.

| Build | Relayout VM / .NET | Input VM / .NET | Cached repaint VM / .NET | Timer VM / .NET |
|---|---:|---:|---:|---:|
| master b6e2c200 | 9.52 / 6.22 | 9.44 / 5.63 | 2.77 / 0.24 | 11.32 / 4.97 |
| 1 + 2: weak identity table, cascade caches | 7.80 / 5.39 | 10.20 / 4.98 | 2.60 / 0.23 | 11.64 / 4.25 |
| 3: closure group in the world | 7.01 / 5.64 | 7.42 / 4.93 | 1.54 / 0.23 | 6.97 / 5.24 |
| 4: no call for a current frame, no idle poll | 7.05 / 5.50 | 7.02 / 5.59 | 0.02 / 0.31 | 6.96 / 5.74 |

Rows by bucket (VM / .NET), master against the final build: style + layout per relayout 5.97 / 5.80
against 5.42 / 5.17 (4.84 / 5.40 in the build before 4, at lower load); thunk init per relayout /
input / timer turn 1.35 / 1.87 / 2.42 against 0.03 / 0.05 / 0.05; native round trips per timer
turn 0.60 against none. Open: 3.9 s against 3.3-3.5 s (.NET 1.8-2.0 s).

1. **Weak identity table.** The identity table behind `PhysicalHash` held every object ever hashed
   for the life of the world, and was rehashed after every collection in which it was used. It is
   now weak, in the collector: a weak-key record (`HeapRecordKind.WeakKeyRecord`, record layout,
   magic 0x45, docs/HEAP-LAYOUTS.md #15) has a first field that does not keep its referent alive.
   `gcScanObject` links each such record it scans (the collection's own walk, or the dirty card
   that holds the field) into a chain through the record's last field (perf slot 180); after the
   Cheney walk the collector replaces a first field in a condemned space by its copy, or by 0 when
   the referent died, and the verifier then checks it as an ordinary slot. `JS_GC_WEAK=0` traces it
   strongly. The table's entries are such records; its refresh after a collection puts the entries
   whose key was cleared on the free list; ids come from a counter (a slot is reused), and
   `PhysicalHash null` is 0 as in .NET. Cost: the identity table's functions are 0.4-0.5% of the
   worker's samples over a 100-iteration run, strong (`JS_GC_WEAK=0`) or weak; on this page its
   keys are held by the inherited-base cache anyway, so weakness changes nothing measurable here.
   It does where keys die: sweep row `physical-hash-transient` (2000 rounds of 1000 objects hashed
   and dropped) matches .NET weak, with the default heap and with a 4 MB heap; strong with a 4 MB
   heap it did not finish within 900 s.
2. **Style + layout regression: the cascade caches, not the identity table.** A long run
   (`ENGINE_MEASURE_ITERATIONS=100`, `JS_GC_PAUSE_LOG`) showed old space growing for the whole
   run (to 45 MB after 171 collections) and every nursery collection promoting about 0.55 MB.
   Cause: every layout indexed the document's stylesheet again (`indexStylesheetWithOrigins` in
   `layoutRootOptimized`), so the caches keyed by the index's identity (`groupedRuleIndexCache`,
   `pseudoContentRulesCache`) gained an entry per layout that no later layout could hit, and
   `inheritedBaseCache` kept up to 20000 parent styles of earlier passes (each pass interns its
   computed styles afresh) with every layer and per-tag base built from them. Before module state
   persisted, each VM call dropped them; .NET pays the same retention with a cheaper collector.
   Fix (engine/, so both legs): the index of the stylesheet laid out last is reused when the
   stylesheet is the same object (`indexStylesheetWithOriginsReused`), the inherited bases start
   over with each layout pass, and the two index-keyed caches hold at most 64 indexes. The same
   100-iteration run: old space bounded (10-27 MB, back to about 11 MB after each full collection),
   promoted 168 MB against 95 MB, collection pauses 787 ms against 440 ms. Style + layout per
   relayout 5.97 -> 5.06 (.NET 5.80 -> 5.12: the .NET leg indexed the sheet every layout as well);
   open style + layout 21 -> 16 ms (.NET 395 -> 342 ms). CSS variable resolution (`resolveVar`,
   `tryResolveVar`) is still the top engine function inside layout (about 15% of the window's
   samples); it is as hot on .NET's side of the same code and did not regress.
3. **Closure group in the world.** The persistent entry (TypedLower, PERSISTENT MODULE STATE)
   built the corpus's closure group at every call. The world's first call now builds it and keeps
   the entry's closure (which reaches the rest) in the slot before the stamp; a later call calls
   that closure and builds nothing. Thunk init per relayout 0.97 -> 0.02, per input 1.87 -> 0.05,
   per timer turn 1.92 -> 0.05; timer turn 11.6 -> 7.0 in all; the entry's code is smaller
   (26.29 MB against 27.02 MB of code, CPS pass 54 s against 95 s).
4. **Largest remaining gaps.** A cached repaint called into the document because the shell made
   every repaint of a VM tab a full frame (`paintExistingLayout` set `ContentDirty`), and the
   measurement and headless drivers' `ensureVmFrameAsync` asked for a frame whatever the flags
   said and left `ContentDirty` set (headless browse then queued a second frame in each
   `renderFrame`). When the last frame was ready at the view and nothing has run in the document
   since, both now return without a call: cached repaint 1.54 -> 0.02 ms (.NET 0.23-0.31, which
   repaints its cached layout). The timer turn polled the parent's network service at every turn
   (0.5-0.6 ms); the child now polls only with a fetch in flight or a socket or peer connection
   opened in the world.

Remaining, ranked by cost per sample (final build):

1. **Open** (one sample): 3.3-3.5 s against 1.8-2.0 s. Parent-side worker start
   (`parent.worker-start`: spawn, runtime, image) 2.0-2.1 s and `configureVm` 0.45-0.54 s;
   first-frame resources 0.15-0.19 s with 13 `font-face-bytes` round trips (0.1-0.16 s);
   host-query marshalling 0.13 s. A worker started ahead of navigation would take the 2 s out.
2. **Transport**, 0.35-0.4 ms per VM call (pipe round trip and thread handoffs): 0.37 per relayout,
   0.72 per input, 1.10 per timer turn.
3. **Two VM calls per input and per timer turn** (dispatch or turn, then a frame): folding the frame
   into the same call would save a transport round trip, an entry and a driver hop (about 0.5 ms).
4. **Paint and serialization**: paint 0.36-0.45 against 0.26-0.29 (1.4-1.6x), serialization
   (display-list writing, response encoding, parent decode) 0.15-0.21 against translate 0.02.
5. **Parent/UI** handoffs 0.22-0.33 per sample (dispatch, driver action, decode).
6. **Collector**: about 0.6 ms of root scanning per nursery collection whatever the nursery holds
   (on the order of one collection per five samples here), and 0.1-0.5 MB promoted per collection.
7. **Input layout mix**: the VM lays out again on pointer-down and pointer-up where .NET lays out on
   pointer-move and pointer-up (same checkpoints); per layout the two are at parity, so the input
   rows differ by which steps relayout, not by layout speed. Not investigated.

Measurement-harness changes: `ENGINE_MEASURE_ITERATIONS=<n>` repeats the interactive scenario's
rounds (default 10).

Evidence: `/tmp/claude-1000/wp/{base,m-A,m-B,m-D,m-E}/` (reports, per-engine JSON, `agg.txt`, load),
long runs `/tmp/claude-1000/wp/{long-strong,long-weak,long-A}/` (pause logs and whole-worker
profiles), layout-window profile `/tmp/claude-1000/wp/prof-base/`, engine symbol maps
`/tmp/claude-1000/wp/engine-perf-*.map`, transient test `/tmp/claude-1000/wp/transient.log`.

Gates on the final build (serial, through heavy.sh): build with `-p:EngineSnapshot=true -m:1`
(engine snapshot self-test matched); `--test` sim 333/333, chrome 58/58, dom-fixture 9/13, storage
44/44, jsruntime 438/441 (master's numbers); `--suspend-conformance-test` total 891 pass 849 xfail 42;
`--engine-vm-replay-test` and `--engine-vm-lifecycle-test` PASS; `tools/gc-stress-gate.sh 16384`
status 1 with master's three IC counter tests only; `GC_STRESS_FULL=4 tools/gc-stress-gate.sh 16384`
status 1 with those and "high-offset heap refs work after minor GC" (`crossed=false` with the right
result: the test's premise under stressed full collections, fixed on branch js-large-string-bugs,
b69ce374); `tools/gc-small-heap-gate.sh` 14 scripts status 0; `tools/engine-oracle-gate.sh` sim 82
cases and corpus 7 cases 0 failing (python-docs VM 3.6 s against .NET 2.5 s), exit 0; FCS sweep
rows=237 green=236 WRONG=0 (`regex-replace` refused as before; `physical-hash-transient` green with
and without stress); headed `--engine=vm https://lobste.rs` rendered and scrolled (screenshots read
back). Transient test (`/tmp/claude-1000/wp/gates/transient.log`): weak 5.5 s with the default
heap, 27 s with a 4 MB heap; strong (`JS_GC_WEAK=0`) 8.9 s, and with a 4 MB heap no result within
900 s.

#### Paint, serialization and root-scan gap (branch `vm-paint-perf`, 2026-11-19)

Item 4 and 6 of the list above. Profiled with tools/gcsample in the paint window (marks 2 to 3,
`GCSAMPLE_WINDOW=2:3`, 400 iterations) and the serialization window (marks 9 to 4), and the
collector with `JS_GC_PAUSE_LOG` over 100 iterations. `--engine-interactive-measure`, three runs
per build, medians of the per-run medians, ms per sample, load average 4.3-5.7 during every run;
every sample phase and checkpoint matched in every run.

| Bucket (VM / .NET) | master 748471a2 | final |
|---|---:|---:|
| paint per relayout | 0.33 / 0.23 | 0.21 / 0.15 |
| paint per input | 0.36 / 0.22 | 0.22 / 0.14 |
| paint per timer turn | 0.34 / 0.23 | 0.23 / 0.15 |
| serialization per relayout (.NET: translate) | 0.16 / 0.02 | 0.09 / 0.01 |
| serialization per input | 0.18 / 0.02 | 0.12 / 0.01 |
| serialization per timer turn | 0.20 / 0.02 | 0.13 / 0.02 |
| style + layout per relayout | 4.63 / 4.76 | 4.18 / 5.19 |
| style + layout per input | 4.31 / 3.33 | 4.16 / 3.52 |
| elapsed per relayout | 6.56 / 5.08 | 5.88 / 5.40 |
| elapsed per timer turn | 7.14 / 4.49 | 5.79 / 3.95 |
| collector root phase per nursery collection (pause log median, µs) | 650 | 164 |

(The .NET leg's style + layout per relayout ranges 4.5-5.4 in master's runs and 5.0-6.2 in the
final ones: load. The root-phase baseline is vm-world-perf's 100-iteration pause log of the same
scenario, `/tmp/claude-1000/wp/long-A/pause.tsv`; the collector's root code did not change
between it and master.)

What was slow, and the four changes (one commit each):

1. **Serialization: one managed call per byte.** The VM entry's writer (and every host query's)
   called `Native.hostBuilderByte`, a reverse transition into managed code per byte with a
   dictionary lookup and a ResizeArray add. Three quarters of the serialization window's samples
   were in the .NET runtime. Bytes now collect in a VM byte[] and cross with
   `Native.hostBuilderBytes builder bytes count` (`browser_buffer_builder_bytes`, one managed copy
   from the bytes block, the reverse of `browser_buffer_copy_bytes`). The segment (marks 9 to 4)
   0.108 -> 0.048 ms per relayout. What is left of the bucket: the per-byte closure of the VM
   writer (`writeFloat` is eight calls; 0.05 ms), and the worker's response encoding and decode on
   the .NET side (`worker.encode-response` 0.02, `worker.collect-effects` 0.013,
   `worker.vm-response-read` 0.008), which are transport, not the VM.
2. **Collector roots: the shape table.** Every collection rewrote the name slot of every
   descriptor of every shape block below ShapeCount (42 per block, also past PropCount) with a
   call of the collector's generic slot routine each, in code whose generator spills every
   intermediate: tens of thousands of calls per nursery collection, nearly all on old strings.
   `gc_next_ref_strided` (hand-assembled next to `gc_next_ref`, the same reference test) finds the
   next name slot that points into condemned space, one call per block. Root phase 650 -> 164 µs
   per nursery collection (`/tmp/claude-1000/vp/long-A/pause.tsv`, the build with this change;
   whole pauses 2.6 -> 0.67 ms median, but the copy share fell too: the baseline run predates the
   cascade-cache fix, so only the root phase compares). What remains is one call
   per block over the whole table and the other roots; scanning only blocks written since the last
   collection would need every descriptor write in the runtime audited, so it was not done.
3. **Paint: font resolution, the largest cluster of the paint window.** `resolveFont`,
   `fontChain`, `effectiveFamilies`, `measureTextForStyle`, with `str_concat` and
   `fsharp_string_to_lower` under them, were about 30% of the VM's paint samples: every run of
   text resolved its family list again, lower-casing each family, joining spec strings for every
   dictionary lookup and scanning the web font keys with a string join per key. In .NET those are
   cheap vectorized string operations; in the VM each is an allocation and a copy. The store now
   keeps a direct-mapped table of 256 resolutions (family list by identity or equality, weight,
   style) valid for one `Generation` (every delivery moves it), holding the face, the synthetic
   bold flag and, once asked, the fallback chain and whether a measurement takes it. Both builds
   run the code, so .NET's paint fell as well (0.23 -> 0.15); the VM's style + layout fell
   4.63 -> 4.18 per relayout and 2.98 -> 2.75 per timer turn.
4. **Shaping cache key.** `shapeUnits` joined `string handle + "|" + coordinate + direction +
   text` before every lookup; the cache is now a dictionary per face instance and direction
   (an int64 key) of dictionaries by text, same entries and limit.

Measured and dropped: a field read of an F# record whose field shape is never relocated (string,
record, union, option, tuple, list, boxed number, closure; only a JS array that outgrows its
storage leaves a forwarding header) with the existing `fsharp_private_immutable_field_get_raw`,
which skips the chase through the value's forwarding headers. The value-forward labels were about
5% of the paint window; three runs showed no change (paint 0.21 -> 0.24, style + layout 4.18 ->
4.26, inside the run-to-run spread), so it was not committed.

Remaining, by measured cost (final build):

- **Paint is still 1.4-1.6x .NET** (0.21-0.23 against 0.14-0.15). No single function stands out
  any more: `paintBoxWithContext` (17% of the window, spread over thousands of addresses: per box
  it tests most of the style for what to draw), shaping and measuring of text (`shapeUnits`,
  `measureTextForStyle`, `glyphsForStyle`, `metricsForStyle`, 3-5% each), and line breaking.
  Paint lays out the lines of every text box again (`TextLayout.breakWordsWithBreak`,
  `measureSegment`, `layoutSegmentsWithBreak` in Paint.fs) where layout already did; both builds
  pay it, and keeping layout's lines in the box would remove it from both.
- **Serialization** 0.09-0.13 against 0.01-0.02: half the VM writer's per-byte closure, half the
  worker's .NET-side encode and read (transport).
- **Collector** about 0.16 ms of roots per nursery collection (see 2).

Evidence: `/tmp/claude-1000/vp/` (measurements `m-base`, `m-A` (changes 1-2), `m-B` (final),
`m-C` (the dropped field read); window profiles `prof-paint-*`, `prof-ser-*` with the perf maps
`perf-*.map`; pause log `long-A/pause.tsv`; scripts in `scripts/`; gate logs in `gates/`).

Gates on the final build (serial, through heavy.sh): build with `-p:EngineSnapshot=true -m:1`
(engine snapshot self-test matched); `tools/lang-name-gate.py` output identical to master's (it
fails on master already); `--test` sim 333/333, chrome 58/58, dom-fixture 9/13, storage 44/44,
jsruntime 439/442 (master's numbers); `--suspend-conformance-test` total 891 pass 849 xfail 42;
`SUSPEND_TIER=hl` pass 435 xfail 449 fail 2 skipped 5 (the two plain-coercion cases, as master);
`--engine-vm-replay-test` and `--engine-vm-lifecycle-test` PASS; `tools/gc-stress-gate.sh 16384`
status 1 only from "strict v4 named read IC caches prototype dynamic-map fields", the same with
`GC_STRESS_VERIFY=0` (the collector's fast paths); test-cps 0 FAIL; `tools/engine-oracle-gate.sh`
sim 82 cases and corpus 7 cases 0 failing; FCS sweep rows=237 green=236 WRONG=0 (`regex-replace`
refused as before); `repr-table.sh` 304 ok; headed `--engine=vm https://lobste.rs` rendered and
scrolled (screenshots read back).

#### Turn cost and open time (branch `vm-turn-cost`, 2026-11-19)

The ranked gaps above, worked in order, one commit each, measured after each with
`--engine-interactive-measure` (five runs per build unless noted, medians of the per-run medians,
ms per sample, VM / .NET). The machine was shared: the load average was 4-5 for the base runs and
6-11 later, and style + layout alone moved by 1-3 ms per sample with it, so the elapsed columns of
builds measured at different loads do not compare well; the buckets that are this branch's subject
(transport, thread switches, calls per sample) are stable under load. Every sample matched .NET's
checkpoint in every run (a mismatch fails the run).

| Build | load | Relayout | Input | Timer | Open (s) | Transport rel / inp / timer | Calls inp / timer |
|---|---|---:|---:|---:|---:|---|---|
| master 748471a2 | 3.8-4.9 | 6.93 / 5.19 | 6.97 / 4.87 | 5.47 / 4.34 | 3.44 / 1.82 | 0.36 / 0.61 / 0.75 | 2 / 3 |
| 1 spare worker (next one at once) | 6.3-6.6 | 7.01 / 5.41 | 7.51 / 4.98 | 8.19 / 4.09 | 3.00 (ready 0.95) | 0.43 / 0.81 / 1.16 | 2 / 3 |
| 2 synchronous transport (spare off) | 5.2-5.6 | 7.18 / 5.55 | 7.09 / 4.97 | 6.12 / 4.26 | 3.45 | 0.22 / 0.37 / 0.48 | 2 / 3 |
| 3 next spare after 5 s | 4.6-5.0 | 6.13 / 5.29 | 6.53 / 5.07 | 5.89 / 4.31 | 2.85 (ready 0.91) | 0.20 / 0.36 / 0.43 | 2 / 3 |
| 4 input / turn and frame in one call | 6.2-6.8 | 6.67 / 5.51 | 6.97 / 5.32 | 5.35 / 4.27 | 2.89 | 0.20 / 0.34 / 0.29 | 1-2 / 2 |
| 5 byte fields as blocks | 6.1-6.7 | 6.63 / 5.16 | 7.34 / 4.91 | 6.36 / 4.15 | 3.05 | 0.24 / 0.36 / 0.36 | 1-2 / 2 |
| 6 queued frame answered by the fold | 7.7-8.5 | 6.34 / 5.43 | 5.93 / 5.06 | 5.16 / 4.56 | 2.96 | 0.19 / 0.22 / 0.34 | 1-2 / 2 |
| 7 VM entry on the request thread | 7.0-7.8 | 6.45 / 4.53 | 6.67 / 4.58 | 6.44 / 4.47 | 3.01 | 0.22 / 0.27 / 0.49 | 1-2 / 2 |
| 8 a no-op input keeps the frame | 7.4-7.6 | 6.76 / 4.66 | 6.35 / 4.58 | 5.93 / 4.64 | 3.14 | 0.23 / 0.22 / 0.39 | 1 / 2 |

Interleaved, master and the final build alternating, six runs each at load 7-9: relayout 9.66 ->
11.04 (.NET 5.36 / 5.67), input 9.40 -> 9.12, timer 9.09 -> 8.39, open 4.16 -> 3.67 s (spare
started at launch) and 1.10 s with the spare up before the navigation (.NET 2.25-2.69 s at that
load); transport 0.64 / 0.93 / 1.38 -> 0.31 / 0.29 / 0.49, VM thread switches 0.09 / 0.15 / 0.15 ->
0.02 / 0.04 / 0.04. The relayout row's elapsed difference is style + layout (6.70 -> 8.10 in the
same runs), which this branch does not touch.

1. **Spare worker.** A browser run (headed, or `--browse`, with `--engine=vm`) keeps one document
   worker started before it is needed (`EngineProcessSupervisor.Spare`): `configureVm` starts it
   before it validates the engine image; a navigation takes it, waiting if it is still starting, and
   attaches its native broker (`NativeForward`; a worker makes no native request before its open);
   a spare that died is discarded and the worker started cold. Tests and tools do not keep one. The
   measurement has `ENGINE_MEASURE_SPARE`: `launch` (default; the spare starts in `configureVm`,
   inside the open sample: a navigation at browser launch), `ready` (`configureVm` and the spare came
   up before the open sample: any later navigation or new tab) and `off`. Open at launch 3.44 ->
   2.85-3.14 s: the spare's start (1.5-1.7 s left of 2.0) overlaps only `configureVm`; with the
   spare ready, 0.91-1.10 s, below .NET's 1.8 s.
2. **Synchronous transport.** Each side reads the pipe on a thread of its own with blocking reads, a
   message is one write (header and payload), neither pipe end is opened for asynchronous I/O, and a
   response completes the parent's promise on the receive thread (the caller's continuation runs
   there up to its next wait; the call's deadline fails the promise). Transport per call 0.36 ->
   0.20-0.22 ms; under load (7-9) 0.64 -> 0.31.
3. **Spare after five seconds.** Measured with 1: the next spare, started as soon as the document
   had opened, overlapped every later sample of the run (they span 0.5-0.7 s) and its two seconds of
   start-up raised the timer turn 5.5 -> 7-8 ms. It now starts 5 s after the navigation took the last
   one (`BROWSER_VM_SPARE_DELAY_MS`).
4. **Input or turn and its frame in one call.** For the tab on screen, an input goes with the frame it
   calls for (worker operation 10: the frame when the input changed layout or paint and does not
   navigate) and a turn with the frame after it (operation 11; the parent asked for one after every
   turn). The frame is rendered at the view of the moment the operation was queued; a view changed
   since, a frame not ready or window commands ask for another as before. A committed fold clears
   the redraw asked for by the operations before it (an earlier clock advance). Background tabs keep
   the separate calls. Timer turn: three transport calls -> two (the clock advance is the
   measurement's), transport 0.43 -> 0.29.
5. **Byte fields as blocks.** `readBytes` / `writeBytes` copy a result (a frame's display list, about
   4 KB) as one block instead of a byte at a time through the reader's closure: parent snapshot
   decode 0.10 -> 0.08 (relayout), 0.17 -> 0.14 (input); worker response encoding 0.025 -> 0.012.
6. **A queued frame request answered by the fold.** The measurement's (and a headed redraw's) frame
   request, queued while the input still ran, rendered the frame the input had just brought back:
   pointer down and up stayed at two frames each. The request now checks when it starts whether the
   last frame was committed at its view with no other operation started since (the coordinator
   counts the operations it starts; one runs at a time, after the previous one completed). Pointer
   down / up: one call each; input transport 0.34 -> 0.22.
7. **VM entry on the request thread.** Each document entry was handed to the persistent JIT thread
   and waited for (two thread switches, 0.035 ms each way). The worker's request loop runs on a
   thread with the JIT stack size that runs an entry itself (`Compile.createDocumentEntryThread`; an
   entry nested in one goes to the persistent thread). VM thread switches per relayout / input /
   timer 0.07 / 0.13 / 0.13 -> 0.02 / 0.03 / 0.04.
8. **A no-op input keeps the frame.** A pointer move that changed neither layout nor paint left the
   frame not current, so the next redraw asked for the same frame again. When the frame was
   committed just before the input, at its view, it stays current: every input step of the scenario
   is one call (key, move, down, up), against two before.

Not done, with what was measured:

- **Spare earlier at launch.** At launch the spare starts in `configureVm` and overlaps only its
  0.5 s; the open still waits 1.5-1.7 s for it. Starting it at process entry (before
  `EngineHost.install` and the window) would overlap more of a launch; a later navigation already
  gets it ready (0.9-1.1 s).
- **One VM entry for input + frame.** The fold is one transport call but still two VM entries
  (input, then frame); one engine dispatch tag for both would save the second entry's setup (thunk
  init 0.02, host-query marshal 0.03-0.06, VM response read 0.01). It needs an engine (VmEntry)
  change; not attempted.
- **Parent decode.** `parent.decode-snapshot` is still 0.08-0.14 ms per call after 5; its remaining
  cost is not the byte copy (decoding the display list goes byte by byte through VmWire's reader,
  shared with the engine). Not investigated further.
- **Timer turn's clock advance** is the measurement's own call (replay clock), one of the timer row's
  two transport calls; a browser timer turn is one call now.

Evidence: `/tmp/claude-1000/vt/` (`m-*` per build, `f-*` interleaved, `agg.txt` and `load.txt` in
each; scripts in `scripts/`; gates in `gates/`).

Gates on the final build (serial, through heavy.sh): build with `-p:EngineSnapshot=true -m:1`;
`--test` sim 333/333, chrome 58/58, dom-fixture 9/13, storage 44/44, jsruntime 439/442 (master's
numbers); `--suspend-conformance-test` total 891 pass 849 xfail 42 (accessor-setter overflow 0);
`--engine-vm-replay-test`, `--engine-vm-lifecycle-test` and `--engine-document-worker-test` (crash
isolation, deadline, recovery, close) PASS; `tools/engine-oracle-gate.sh` sim 82 cases and corpus 7
cases 0 failing, exit 0; `tools/gc-stress-gate.sh 16384` status 1 with only master's "strict v4 named
read IC caches prototype dynamic-map fields" outside the IC counter tests; `--browse
https://lobste.rs` with and without `--engine=vm` without script errors; headed `--engine=vm
https://lobste.rs` rendered, navigated to /recent on the spare worker (the next spare started 5 s
later) and scrolled (screenshots read back).

#### Open cost at launch (branch `vm-open-cost`, 2026-11-19)

The open of a VM tab at browser launch, item "Spare earlier at launch" above. Method:
`--engine-interactive-measure` with start-up marks (`ENGINE_START_LOG=<file>`: one line per mark with
a Stopwatch timestamp, the process and the .NET JIT's method count and time so far; harness spawn,
main entry, worker pipe, packs, validation, snapshot load phases, runtime init, entry, ready, open),
the JIT's method list per window (`DOTNET_JitDisasmSummary`, a standalone worker started against a
socket of its own), and tools/gcsample. Five runs per build, base (master ccef1a06 with the marks)
and final interleaved, load average 2.4-2.7, medians; every sample phase and checkpoint matched in
every run (16 of 16).

Where a document worker's start went (spawn to ready, 2.14 s at base, ms since the spawn):

| Phase | base | final | what it was |
|---|---:|---:|---|
| spawn -> main (.NET runtime) | 55 | 55 | |
| main -> pipe connected | 56 | 65 | |
| .NET font store (`EngineHost.install`) | 423 | - | one fc-match process per catalog family (about 30), never read: a VM document asks the parent |
| packs | 76 | 66 | JIT of the pack installation |
| validation of the whole image (`validateForPublication`) | 389 | - | reading `browserRuntimeThunkLabels` deserialized every browser QuoteLang quotation; the worker's load checks key, extension and bindings anyway |
| runtime entry -> no-collection scope | 456 | 11 | `Js.Runtime.Builtins` static init: `StableAlloc.allocFixed` zeroed each fixed mapping a byte at a time (the DOM ring is 128 MiB) |
| snapshot load (key, code map, builtins, image) | 31 | 34 | |
| heap init, core init, world from image | 90 | 61 | (the fanout table reset: one memset) |
| lazy compilation | 541 | 1 | republishing `compiledCountNative` compiled a QuoteLang thunk, JIT-compiling 2400 compiler methods |
| shared-buffer builtins, host, export | 8 (cold: 340) | 14 | the first touch of BrowserDomBridge deserialized the quotations (the base paid it in validation) |
| **spawn -> ready** | **2140** | **328** | |

Launch (`ENGINE_MEASURE_SPARE=launch`, now the spare at process entry; base: in configureVm):

| | base VM | final VM | base .NET | final .NET |
|---|---:|---:|---:|---:|
| child spawn -> first frame | 3050 | 1128 | 2490 | 1195 |
| open sample | 2620 | 836 | 1640 | 879 |
| of it: configureVm | 432 | 93 | | |
| of it: waiting for the worker | 1425 | 15 | | |
| child ready (before the open sample) | 421 | 284 | 431 | 277 |

Cold worker at navigation (`off`): open 3062 -> 1136 ms (.NET 1625 -> 897), `parent.worker-start`
1871 -> 324 ms. The other rows did not move beyond their spread (VM relayout 4.81 / 4.98, input 5.21
/ 5.28, timer 3.81 / 4.23 ms, ranges overlapping; .NET 5.08 / 4.17, 4.28 / 3.70, 3.69 / 3.54).
.NET's open fell as well: its JS runtime start paid the same allocFixed zeroing and lazy-compilation
republish, and its measurement child's ready the fontconfig queries.

Commits (one change each):

1. Start-up marks (`ENGINE_START_LOG`), two commits.
2. **`StableAlloc.allocFixed`** no longer writes zeros a byte at a time into a fresh anonymous
   mapping (every process that starts the JS runtime: 0.43 s, and the DOM ring's 128 MiB committed).
3. **Snapshot load keeps the image's `compiledCountNative`**: since the builtin reads fixed cells
   (9e3f423b), the snapshot's builtin and the image's global are valid; no new builtin, publish or
   image recapture (`refreshLazyCompilationGlobals` removed).
4. **Document worker**: no .NET font store, no second validation of the image (configureVm in the
   browser still validates).
5. **Browser QuoteLang installers read a quotation only to compile it** (`getQuoteLangThunk`,
   `runQuoteLangInstaller` and the installer table take functions): a quotation module deserializes
   all its quotations at the first read.
6. **FontCache asks fontconfig for a store's pending families in parallel**, then loads faces and
   records answers in the former order (same handles): the shell's .NET font store before the window.
7. **The spare starts at process entry** of a browser run (`App.EngineVm.startSpareWorker`, first in
   `main`); the measurement's `launch` does the same at its child's entry (`configure` is the former
   launch mode), and the report prints the child's spawn-to-first-frame for both engines
   (`ENGINE_INTERACTIVE_FIRST_FRAME`).
8. The named-shape fanout table (4 MiB) is cleared with one memset at a world reset, not at module
   initialization.
9. **No welcome page when a headed VM run opens a URL**: its document took the spare at launch, and
   the URL's navigation a moment later started a worker of its own (the next spare comes 5 s after a
   navigation).

Headed launch, `--engine=vm https://lobste.rs` (start-up marks, one run each, ms from main entry):
base: welcome page opened on the spare at 2417, the page's own worker spawned cold at 1949 and ready
at 3793, the page's document open done at 4155. Final: spare ready at 371, the page's document
(after its network fetch) open-start 1066, open done 1443.

What is left of the VM's open (final, open sample 836 ms at launch), measured:

- **The first frame after the open** (open-done to first frame, about 550 ms): resource settle
  146 ms, host-query marshal 94 ms over 63 queries, font bytes 13 `font-face-bytes` round trips
  (77 ms), the first turn 157 ms (page scripts), drive 44 ms. Most of this is the worker's first use
  of its managed code (cold .NET JIT: 600 methods during the open) and the VM's first run of each
  path; not investigated further.
- **The open request** (worker open-start to open-done) 143 ms.
- **configureVm in the browser** 93 ms: pack installation (JIT, about 65 ms) and the image
  validation. It runs at launch before the window, overlapped by the spare.
- **The worker's start** is 0.33 s: .NET start-up and pipe 120 ms, packs 66, Builtins static init
  11, snapshot load 34, heap / core / world 61. Starting the runtime and connecting the pipe
  concurrently, or ReadyToRun for the worker's assemblies, would take part of the rest.

Evidence: `/tmp/claude-1000/vo/` (`f1`, `f2`, `f2-off`: interleaved runs, `a` = base, `*.start.txt`
start-up marks, `*.open.txt` open buckets, `*.agg.txt` all rows; `headed-*.start`; scripts in
`scripts/`, including `worker1.py`, which starts one worker against a socket of its own).

Gates (serial, through heavy.sh; the build of 8 plus the measurements, then --test, the worker test
and --browse again on the final build): build with `-p:EngineSnapshot=true -m:1` (engine snapshot
self-test matched); `--test` sim 333/333, chrome 58/58, dom-fixture 9/13, storage 44/44, jsruntime
440/443 (master's numbers); `--suspend-conformance-test` total 891 pass 850 xfail 41 (accessor-setter
overflow 0); `--engine-vm-replay-test`, `--engine-vm-lifecycle-test`, `--engine-document-worker-test`
(crash isolation, deadline, recovery, close) PASS; `tools/engine-oracle-gate.sh` sim 82 and corpus 7
cases 0 failing; `tools/gc-stress-gate.sh 16384` status 1 only from "strict v4 named read IC caches
prototype dynamic-map fields"; `--browse https://lobste.rs` with and without `--engine=vm` without
script errors; headed `--engine=vm https://lobste.rs` rendered (screenshot read back).

#### Layout-owned paint lines (2026-11-21)

Layout marks positioned text fragments and retains the measured lines of standalone
text boxes. Paint consumes those two forms without segmenting, measuring words, or
breaking either form again. Final-width changes to standalone boxes prepare their
lines during layout; alignment-only changes rebase the existing word offsets.
The untransformed box text remains available to selection and hit testing.

A managed probe with inline wrapping, a multiline generated pseudo-element, and
preformatted tabs and newlines emitted the same text before and after the change.
Paint's calls to the width measurer dropped from 34 to 0 on each of two repaints.
Ellipsis still measures candidates at paint time because the active clip width is
only known there.

The simulator's 335 cases pass, including display-list checks for positioned inline
alignment and multiline block pseudo content.
VM and .NET match on all 82 simulator and seven recorded-page oracle cases. Compared
with the previous build, all 82 simulator lists and five of seven recorded-page lists
are unchanged. GitHub and Wikipedia each add one space draw; GitHub also shifts
three centered words horizontally to use the layout positions.

Interactive panel paint time in ms (median of three per-run medians, baseline and
updated builds alternated; all interactive checkpoints matched):

| Operation | VM before | VM after | .NET before | .NET after |
|---|---:|---:|---:|---:|
| Relayout | 0.28 | 0.20 | 0.17 | 0.11 |
| Input | 0.29 | 0.21 | 0.16 | 0.10 |
| Timer turn | 0.34 | 0.20 | 0.16 | 0.11 |

Paint is faster in both engines; VM paint remains slower than .NET. This change
does not address frame serialization or nursery root scanning.

#### Follow-up profiling and browser correctness

- Long interactive run: the previous build completed 60 iterations without GC
  verification; `38fd8fdaee` lost the VM worker. Verification aborts in both
  snapshots at collection 2: the catch frame incorrectly traces saved R10, whose
  raw value is the writer's 65,536-byte buffer capacity. Without verification
  the new build reads unrelated bytes at heap offset `0x10000` as a RegExp header
  and reports a false out-of-memory error. This is not heap exhaustion.
- GC timing on three completed ten-iteration runs of `38fd8fdaee`: 96 minor
  collections, root-phase p50/p95 214/691 µs, total pause p50/p95 425/5124 µs.
  The root bucket includes more than the shape-table scan. This does not
  justify changing root coverage before fixing the catch-frame bug.
- Isolated startup experiment: Crossgen2 10.0.12 on `App.dll` only, using the
  same engine snapshots in both arms with framework ReadyToRun enabled.
  Three alternating pairs matched all interactive checkpoints. VM child
  spawn-to-first-frame median went from 1550 to 1315 ms; .NET from 1318 to
  1284 ms. Worker-open JIT count went from 565 to 226 methods; `App.dll` grew
  from 5.4 to 9.8 MB. No packaging change.
  Repeat on `b59c506b4e` (same typed image in both arms, Crossgen2 10.0.12,
  framework ReadyToRun enabled, five alternating launch-spare pairs):
  all ten interactive checkpoint comparisons passed. VM spawn-to-first-frame
  median was 1215 → 1110 ms (paired median −111 ms, all five pairs improved),
  and .NET was 1315 → 1269 ms (paired median −64 ms). Worker-open JIT count
  was 569 → 230 methods. `App.dll` grew from 5,469,184 to 9,939,968 bytes
  (+82%); retain the startup/size trade-off as evidence, not a packaging
  change. Raw traces and phase reports: `/tmp/browser-r2r-repeat.X9OhgE`.
- Correctness: sim 335/335, chrome 58/58, DOM fixtures 9/13, storage 44/44,
  baseline JS 440/443 (three IC counts), suspension 850 pass and 41 expected
  failures. VM lifecycle, replay, and worker recovery passed. DOM bridge
  surface and network both reproduced a fetch response-body unresolved
  binding also present before `38fd8fdaee`. VM/.NET frame agreement does not
  detect layout defects shared by both, or establish JS spec conformance.
  A repeated named `Proxy` read returned `60:0` (sum:trap calls) here versus
  `200:20` in Node: the production baseline skipped the getter trap. Prioritize
  this and the response-body failure on the JS/DOM track; on the renderer track,
  shrink the shared Lobsters title/tag overlap to a spec-derived geometry test.

The catch frame now derives its saved-register bitmap from live-in values.
A separate bitmap protects stack homes through the dynamic extent of the try;
both descriptors are removed on exit. The typed image self-test and the CPS
runner passed. The 60-iteration interactive run matched all checkpoints both
normally and with `JS_GC_VERIFY=1 JS_GC_POISON=2`.

The shared `VmWire` writer encodes fixed-width fields and UTF-16 spans directly
into its buffer. It reuses the existing host bulk-copy primitive. In three
interleaved pairs, the median VM serialization-window times went from 78 to
51 µs (relayout), 77 to 61 µs (input), and 89 to 50 µs (timer), with all
checkpoints matching. These are the VM writer bucket, not transport or paint.

Reprofiled paint with symbols from the new engine image. Of 76 sampled
instructions in the paint window, 60 mapped to JIT symbols. Glyph position and
shaping functions recurred, but no individual symbol had more than four
samples. This does not identify a target for another paint patch.

Delayed-image probe: a loopback server held a cacheable 100×60 PNG body while
the VM drove four frames. The held frames stayed unready, emitted no bitmap,
and fired no load or error. After release, the document reported one image
error and no image load despite the server accepting repeated GETs and serving
the same PNG. Fix or isolate this correctness failure before skipping pending
resource layouts. The existing VM frame marks cannot distinguish a layout
cache hit from an executed layout pass.

#### Next: browser correctness before more tuning

1. **VM interaction — delayed image completion.** Start with the gated PNG
   failure above. Compare the same HTTP fixture in both engines, tracing
   response delivery, decode and the resource checkpoint. Require the image
   to paint at 100×60 and fire one `load` and no `error`, whether frame or
   script checkpoint consumes the completion first. Only then test skipping
   pending-resource relayouts with an actual layout-pass count.
2. **Production JavaScript — named Proxy reads.** In parallel, fix the
   Node-confirmed skipped `get` trap. Check the receiver and trap count at
   a warmed named-read site, then run the production baseline gates with
   and without GC stress. Handle the DOM bridge's fetch-body error separately.
3. **Shared rendering — Lobsters title/tag overlap.** Minimize the page to a
   fixture with independent expected line and badge geometry. Check a width
   where the tags fit and one where they must wrap, then inspect the headed
   result. VM/.NET agreement alone cannot validate the shared layout.

Repeat ReadyToRun measurements before changing packaging. Defer dirty-only
shape roots until the shape scan itself is measured, and further paint changes
until a profile identifies a dominant cost.

The minimized Lobsters title-and-badges case reproduced excess vertical space
at narrow width, not overlapping boxes. The breaker reserved descent from the
first text baseline while placement centered the entire inline-block.
`vertical-align: middle` now uses the same extents for line breaking and box
placement; raw text runs keep their baseline placement. The geometry regression,
336 simulator tests, 82 simulator oracle cases and seven recorded pages passed.
Headed checks at 1000 px and 220 px show badges beside and below the title,
respectively, without the extra narrow gap.

The delayed-image `error` was a fixture setup issue: it had not started the
asynchronous image decoder. With the decoder initialized, the VM delivered a
bitmap and fired `load`, but `complete` and natural dimensions still decoded
the packed status as a Smi instead of a JS heap number. The thin DOM now reads
the exact numeric value before unpacking. The compiled lifecycle test checks
pending state, one GET, one image and window load, and 100×60 natural and layout
dimensions inside the listener, with both frame/checkpoint orders. Pending
resource relayout is unchanged.

The production JavaScript `Proxy` constructor now creates a distinct wrapper
instead of returning the target. Named and computed reads bypass ordinary
inline-cache lookup for proxies and look up the current `get` trap on each
read. A missing trap forwards to the target with the original receiver.
Constructor-only dispatch and transparent defaults cover the behavior the old
placeholder supplied, including calls, writes, enumeration and reflection.
Node comparison probes match for warm sites, handler mutation, nested and symbol
reads, callable targets and reflection, both normally and with forced collection.
This is not complete coverage of every Proxy internal method or trap.

The thin DOM's inline style, dataset and VM computed-style wrappers now use
the same handler contract. Their handlers have no inherited page properties.
Style methods resolve the wrapper's target before reading the owning node
and computed-style flag; ordinary object hidden slots do not belong to the
Proxy payload.
The typed VM lifecycle verifies click-driven style paint invalidation,
dataset property and membership forwarding, and read-only computed style.
The managed created-elements surface probe reports identical output before
and after the migration: dataset round-trips, but unrelated assertions in
the same probe still fail.

The fetch host-chain fixture's unresolved binding was `TextDecoder`, not a
response-body failure: indexed reads, `Response.text()` and clone JSON already
worked. The shared browser installer now provides UTF-8 `TextDecoder`, including
sliced byte views, streaming, BOM handling and fatal decoding. Direct
ArrayBuffer and DataView ranges don't use page-visible metadata; typed-array
ranges still use the runtime's existing public metadata. Other encodings are
not implemented. All 19 network cases passed normally and at GC stress 4096
with verification and poisoning, including the existing host-chain test and
the new decoder edge case.
The rebuilt typed snapshot matched its .NET oracle and passed the VM lifecycle.

A temporary typed-engine probe counted executed `VmDocument.layout` passes
separately from root reuse. With the PNG body gated after headers, all four
unchanged ticks ran layout and none of the four pumps did, in each order.
On completion, a pump ran layout for `getBoundingClientRect()` inside the
load listener, then the first ready frame ran layout again. After settling,
all four unchanged ticks reused the root in each order. Thus a completion
can matter before the next frame; skipping pending-resource invalidation must
preserve the listener's geometry as well as the first ready frame.

Live stylesheet GETs use synchronous native query 2: holding the response
body held document open instead of producing pending frames. Replay serves
that query immediately from its recording. To exercise the engine's separate
`PendingStyles` branch, the probe returned `"loading"` from native query 2
for the gated URL, then delivered CSS through the normal response path.
In each order the four held ticks ran four layout passes; pumps ran none.
The first tick after release ran layout and painted the expected rectangle.
With pump first, the pump consumed CSS before the tick; with tick first,
the tick painted immediately but readiness was published on the next pump.
Four stable ticks then reused the root in each order.

VM frame readiness now polls pending images without discarding layout.
Image, iframe and font delivery invalidate both the document's root layout
and its subtree cache before scripts can read geometry. Scale changes still
invalidate layout, and the bounded post-paint settle loop is unchanged.
JS image state, layout and paint use the same authored key in the document
resource store. The store rebases when the document's base changes; settlement
resolves the key for the host. `worker.vm.frame.layout-reuse` now counts
reuse separately from `worker.vm.frame.style-layout`, with no additional
native queries.

The held-PNG lifecycle gate counted four reuses and zero frame layout calls
in each Pump/Tick order, down from four layout calls. It gates on the host
decode before deciding whether Tick or Pump sees the completion first. The
first painted image and the load listener's synchronous rect are 100×60,
including a completion pumped before the document's first frame.
Replay also verifies that a fresh image read immediately after a same-origin
history replacement does not reuse the previous base's decoded image.
The typed snapshot self-test, deterministic replay and normal lifecycle passed.
Lifecycle also passed with a 1 MiB GC stress interval, verification every 16
collections and trap poisoning. The 16 KiB interval with verification after
every collection timed out at the initial frame, before the image cases.

The remaining stylesheet question is request blocking in the production
transport, separate from the engine's synthetic pending-sheet branch.

#### Stylesheet critical path in the document worker

`EngineDocumentSession.StartAsync` waits for the worker's open response,
including the initial parser drive. The VM's resource refresh walks discovered
links in document order. Each link and each recursively discovered `@import`
waits for its body on native query 2 before parsing its rules or visiting the
next sibling sheet. This differs from script fetching, which can return pending
on query 15. Making query 2's broker handler a task would not remove the wait:
the worker still needs the query result before it can continue the walk.

Measured at `9919d69cd9` using the production `EngineDocumentSession` and a
fresh worker per open, with HTML supplied directly and no spare worker. A
same-origin loopback server sent headers and one CSS byte before each 200 ms
body hold. URLs were unique, responses `no-store`, and the server handled
requests concurrently. Five alternating rounds, excluding one warmup:

| Case | Start → open ack (ms) | Start → first styled frame (ms) | Native fetch time (ms) |
|---|---:|---:|---:|
| Inline CSS, no network | 435 | 720 | 0 |
| One unheld external sheet | 434 | 698 | 1 |
| One held sheet | 620 | 909 | 205 |
| Two held sibling sheets | 825 | 1085 | 407 |

These are medians. Within rounds, one hold added **195 ms** to open versus
unheld CSS; two added **393 ms** to open and **383 ms** to first styled frame.
The second request reached the server **4.9–10.0 ms after** the first body's
release in every two-sheet run. Native fetch counts were 0/1/1/2 as expected.
Both sheets' distinct rules were visible in the first frame, and the later
sibling won their same-specificity conflict. This is a controlled body-delay
measurement, not a field estimate or a test of reverse completion order.
Raw samples: `/tmp/browser-css-worker-probe/worker-final.log`.

The narrow scheduling candidate is to start already-discovered sibling link
requests together, then apply their results in document order at the same
barrier. Imports remain dependent on their parent body and resolve relative
URLs against its effective URL after redirects. Preserve import media/layers,
cycle checking, deduplication, failure handling and script-visible CSS.
Do not change every query-2 consumer: static iframe stylesheet loading
treats `"loading"` as failure, and deferred scripts do not have the classic
parser-blocking script's pending-styles check. A general asynchronous change
would need to address both before yielding an incomplete stylesheet.

The implementation batches only uncached link URLs already discovered in
one refresh. Query 22 starts up to eight fetches in the native session and
acknowledges registration; query 2 consumes each result with the same
single-resource body limit, effective URL and failure handling as before.
Each wave is fully runnable, so an import can look up a prefetched sibling
without waiting for a slot held by a different result. Large registration
messages fall back to the ordinary fetch path. The VM still assembles
the cascade and waits at the existing parser barrier; no incomplete sheet
is exposed to scripts or the first frame. URL deduplication applies to
requests, not rule occurrences.

The worker regression holds both bodies until both requests arrive, serves
the later sheet first, and repeats the first link without a second request.
A following blocking script's geometry and the first frame both see the
later cascade winner and both sheets' independent rules. The typed snapshot
matched its .NET oracle; worker, lifecycle, replay and the 19-case network
suite passed.

Five alternating before/after pairs for each scenario, fresh workers and a
200 ms body hold per delayed sheet. All 50 trials checked script geometry
and first-frame colors. Before the change only the first request had arrived
when the first body was released; afterwards all two or four had arrived
in every trial.

| Scenario | Paired change to open ack (ms) | Paired change to first styled frame (ms) |
|---|---:|---:|
| Inline CSS | +5 | +2 |
| One unheld external sheet | +9 | +10 |
| One held sheet | −15 | −18 |
| Two held siblings | −275 | −280 |
| Four held siblings | −636 | −635 |

The single-sheet controls bypass batching; their small shifts are not evidence
of a single-sheet speedup or regression. Measurements include cold worker
startup and a blocking geometry read; compare paired deltas rather than the
absolute timings in the earlier, script-free experiment. Raw samples:
`/tmp/browser-css-integration.6wEajG/stylesheet-timing.log`.

#### Recorded page worker opens

The old engine corpus concatenates linked CSS and omits external JS. To
measure the actual parser and stylesheet paths, capture fresh HTML and
individual responses for linked stylesheets, discovered imports, scripts
and their static assets. Replay identical URL/body/effective-URL mappings
through production document workers, with IPv4/IPv6 socket creation blocked.
This preserves resource bytes but deliberately removes network latency,
and is not a correctness oracle for the original live sites. The page
list is Lobsters, React and MDN's flexbox guide; Python's builtins page
was excluded after the post-batching worker reset the connection during
open. MDN had 17 linked stylesheets in the capture.

Compared `819a21cdb7` and `0cbe10c96f`, three alternating fresh-worker pairs
per page. In all 18 runs the first ready frame arrived on the first
pump-and-frame after the initial frame. The initial draw list, raster image
pixels and ready-frame draw list matched within each page in both arms.

| Page | Open before → after (ms) | First ready before → after (ms) | After: worker startup / parser drive (ms) | After: stylesheet/import queries (ms) | After: first-frame style/layout / paint (ms) |
|---|---:|---:|---:|---:|---:|
| Lobsters | 782 → 751 | 2634 → 2530 | 346 / 274 | 3 (6) | 789 / 53 |
| React | 4060 → 4190 | 17815 → 17905 | 355 / 3187 | 1 (1) | 7971 / 123 |
| MDN | 1900 → 1941 | 6746 → 6787 | 340 / 1233 | 10 (25) | 3521 / 258 |

Per-arm medians; the paired open deltas were −15, −4 and +52 ms respectively.
Parser drive includes CSS parsing and script execution; the native fetch
bucket includes both links and imports and is replay/marshalling time, not
live HTTP. This run establishes neither a live-page speedup nor a repeatable
offline open change. It points to first-frame style/layout, especially React,
before more stylesheet scheduling. React's first frame ran layout twice
because the post-paint settle returned a delivery. Delivery clears the entire
subtree cache; classify the delivered resource and profile both passes before
changing invalidation. Fonts and intrinsic image sizing can change geometry.
Recordings and traces: `/tmp/browser-recorded-open.VkU3SR`.

A follow-up CPU sample used the layout-only marker window (8 → 2) on the
recorded React page after the array fix. Of 11,772 samples, 12.7% landed
in `Cascade.matches` and another 6.4% in one of its inlined array-push
fallbacks; shorthand expansion was also visible. This samples layout
work through the ready frame, not just the first invocation. Both class
selector paths split the full class attribute into a temporary array of
strings for each comparison. Scanning the existing class tokens in place
cut the first-frame style/layout bucket by a paired median 797 ms, first
frame by 615 ms and first ready frame by 897 ms (three alternating pairs
against the same post-array-fix build; both passes still ran). Initial
and ready draw lists and initial raster pixels matched in all six runs.
Managed simulator: 336/336; typed snapshot self-test matched the .NET
oracle. The multiple-layout delivery edge is unchanged.

#### React's post-paint resource delivery

In the recorded React first frame, the pre-layout native waits account
for the font catalog, 32 system-font matches and 13 face reads. The
post-paint settle round took 76 native calls, matching the 38 URL
resolutions and 38 image polls in both count and elapsed time. No
pending image needed another native poll in the final settle check.
The second layout was therefore caused by image delivery, not font
delivery or a second stylesheet fetch. These counts do not establish
whether any of those images supplied a size that layout had requested.

Pending intrinsic-size reads now register the authored image key in the
owning document's resource store. Delivery removes the key and triggers
layout invalidation only if a sizing lookup depended on it. A paint-only
delivery still schedules the existing settle repaint, but can reuse the
root and its subtree cache. Font and iframe delivery still invalidate
layout, and the managed incremental layout keeps its existing dirty-node
handling.

The typed replay exercises both sides of this split: a fixed-size image
repaints using the existing layout, and an unsized image relayouts to
its decoded dimensions. The delayed-image and interaction lifecycle
gate passes, and the managed simulator passes 336/336.

Recorded React still runs two layouts inside the first frame in all
three alternating before/after pairs: at least one delivered image
matches a pending intrinsic-size read. First and ready frame extents,
draw lists and raster hashes match in all six runs. The first-frame
layout count did not improve. Next, identify which image reads force
the second pass and whether delivery changes their used dimensions.
If it does, measure reusing unaffected layout subtrees instead of
skipping the pass.

The first ready turn, separate from the initial frame, does benefit
from the paint-only path. In the same three pairs it changes from one
full style/layout pass to one layout reuse. The ready-turn call dropped
by a paired median 3.73 s; its draw list and raster still match.

#### Isolating the first-frame trigger

In an offline replay of the compiled renderer, the host returned
`pending` for selected image polls without changing the recording, CSS
or font requests. Delivering just the eight `/images/home/community/`
WebP files (each used twice) still caused two layouts. Holding just
those files let the other deliveries repaint with one layout and one
reuse. Releasing the eight on a subsequent tick, without advancing
the replay clock or pumping events, caused a full layout: document
extent changed from 2720 × 9265.84 to 6720 × 9850.84 CSS pixels.
The settled draw list matched the unmodified replay.
Each of the eight also forces a second layout when delivered alone;
all eight solo runs regain the same ready-frame draw hash after the
remaining images are released.

The same read-only VM `getBoundingClientRect()` query before and after
release shows all 16 photo boxes changing from 300 × 150 to 800 px
wide and 513–735 px tall. Their positions also move. Skipping this
layout would preserve incorrect geometry.

A separate managed differential used the captured HTML, linked CSS
and WebP dimensions, with offline fonts, no scripts and other images
still pending. Removing the 77 cache entries on the changed nodes'
paths to the root retained 2,340 of 2,417 entries. The second pass
performed 178 layout computations instead of 5,440; the final
recursive geometry and all 11,893 paint operations matched the
full-cache-clear run. This is a managed work-count result, not a
measured VM speedup or proof for arbitrary documents.

For VM path eviction, track the owning layout tree as well as the
resource dependency: the document's ordinary node index omits
shadow descendants, and iframe paint has its own node-ID namespace.
Evict every width variant on the affected paths; a dirty flag alone
does not remove old entries in subtrees that layout skips. Keep
full invalidation where ownership is unknown. Compare against full
invalidation for shared URLs, responsive selection, hidden subtrees,
geometry reads before a frame, and `display:contents` in flex/grid,
where relayout callbacks also use node IDs.

The capture also exposed a separate sizing defect. A managed oracle
with a 200 px-wide image parsed compact `aspect-ratio:4/3` as an
unrecognized length. Spaced `4 / 3` reached the computed style, but
the image auto-height branch still used the natural ratio after
decode (200 × 133.25 instead of 200 × 150). Fix and test separately:
supporting the declared ratio does not establish that intrinsic
width is avoidable inside the marquee's flex sizing.

#### Typed VM selective image eviction

During an owned document layout, an unresolved intrinsic-size read
records the image node and its ancestor IDs under the authored image
key. The recorded path includes shadow hosts, does not depend on
the DOM query index, and keeps no node references. It lasts until
terminal delivery or resource rebase. The VM drops the rendered
root and removes the affected entries (all cached widths) before
dispatching resource events or answering geometry reads.

An intrinsic read outside that ownership scope, an iframe document
completion, or a document that published `display:contents` callbacks
or injected subgrid tracks still takes the full-clear path. Fonts
and device scale keep full invalidation. Neither selective eviction
nor the fallback changes paint-only image delivery.

The typed snapshot self-test matches .NET. VM replay, lifecycle and
managed simulator (336/336) pass. The replay regression holds a
shared PNG across light and shadow DOM, then opens a hidden subtree at
a narrower viewport. A separate full-clear comparison exercises a
flex item's constrained width: the image changes from 120 × 150 to
120 × 72, with matching geometry, draw list and decoded image bytes.
A nested iframe and root image read the same PNG URL; releasing it
takes the full-clear fallback and matches the reference's geometry
and image output.

Holding the eight React community WebPs until the next frame
isolated the second style/layout pass. On release at the same
viewport, selective eviction took 200 ms versus 3,592 ms with a
full clear (one comparison). The VM image rectangles, frame extents,
draw list and decoded image bytes matched.

With normal delivery in three alternating offline pairs, React
still ran two layouts, but total first-frame style/layout fell by a
paired median 3.41 s and the first-frame call by 3.35 s. First and
ready frames matched in extent, canonical draw list and decoded
image bytes in all six runs.

#### Standalone Wasm and the page boundary

Before the native page integration, a valid exported `i32.add` failed at
LowIR lowering because the Wasm front end did not state the linear-memory
base parameter's kind. The page realm had no `WebAssembly` installation.
For the current execution evidence and next milestones see the
[native Wasm roadmap](WASM-ROADMAP.md).

The standalone path states Wasm operand and linear-memory pointer
kinds in its own front end. `tools/heavy.sh -t 120 -m 3 dotnet run
--project wasm/Wasm.fsproj` is the focused compile-and-execute gate.
It exercises both the bounded validator/native instance and a separate
trusted-input path; the latter is not a sandbox. The old instruction-encoding dump remains under `--encode`.
The gate passes integer arithmetic, direct-call argument order,
if-without-else branches, 64-bit arithmetic, and linear-memory
round trips including a load before a write to the same address.
Wasm no longer changes the process-wide JS write barrier setting.

Do not expose the old `WasmHost` to pages. It has unchecked native
linear-memory access, stub imports, and does not retain ownership of
compiled code. A page implementation needs validation, instance-owned
code and memory, bounds-checked accesses, correct import/table dispatch
and recoverable Wasm traps; its compiler must not disable the JS write
barrier process-wide.

The larger workload is a pinned jSquash AVIF decoder, not native
`<img>` support. In Node, `@jsquash/avif` 2.1.1's 1,170,930-byte
module has 31 function imports and 11 exports. On the repository's
`app/assets/test-images/kimono.avif` it returned 722 × 1024 pixels,
2,957,312 RGBA bytes, SHA-256
`5e58eb117a175dea0945589e952abd9ccc807a5cc9993306d43acf51d36bb1d6`.
Decoder module SHA-256:
`5c35dde23dfd862088a49a6b8a9fe81f9f9a1a46aaa27de7efd7baa7611c4b47`.
The local parser now reads its 898 defined functions after fixing
the missing `end` consumption for an `if` without `else`; codec
execution has not been verified outside Node.

#### Browser Wasm uses the shared compiler

Wasm is a front end to HighLang → CPS → LowIR → native code, not a
second execution engine. The page API uses the same native path for
the validated subset. Do not reconnect the legacy raw-address host
or bypass the shared compiler.

The checked path admits structured branches and loops, i32 arithmetic,
private globals, active data and bounded direct and indirect calls.
Validation precedes lowering and bounds expanded call cost; one fuel
budget covers nested calls and loop iterations. The compiled module
owns executable code shared across instances; each instance owns its
mutable state. No native address or unchecked export index leaves the API.

Page `WebAssembly.Module`, `Instance`, `validate`, `compile`,
and `instantiate` call that path through a small marshaling facade.
Realm checkpoints retain managed module and instance handles, and a
per-realm epoch prevents an old export from resolving a handle in a
different realm. Navigation and disposal release native instances.
The browser fixture checks view ranges, byte snapshots, signed i32
results, direct calls, malformed inputs, and promise settlement.

Validated modules can declare one linear memory of up to four pages.
Exported memories share a genuine JS ArrayBuffer. Native code checks the zero-extended wasm32
address, unsigned offset and access width before loads and stores.
An out-of-bounds access stops the whole Wasm call chain and the page
receives `WebAssembly.RuntimeError`; the instance remains callable.
JS `Memory.grow` replaces the exported buffer and detaches old views, including for `grow(0)`;
the native `memory.grow` instruction is supported only for private memory. JS can read a fixed
exported table and call its i32 functions. JS function imports can reenter Wasm and grow its
memory. Imports accept i32 parameters and void, i32 or f64 results; JS-callable Wasm exports
remain i32/void. Table mutation remains unavailable. See [the Wasm roadmap](WASM-ROADMAP.md) for fixture-level
evidence and the remaining compiler, runtime and integration gates.

The pinned jSquash AVIF module declares 256 initial memory pages
(16 MiB), a 648-entry function table, and 374 data segments. `tools/wasm-avif-page-gate.mjs`
loads the actual package, receives pixels from the page and checks their digest. The reference
browser passes; our browser loads the unmodified JS glue and requests the real Wasm binary,
but rejects the module before instantiation.
