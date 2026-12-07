# Architecture Rules

## COMPILE/RUNTIME SEPARATION — NAMES ARE OPAQUE

**ALL names are opaque to the compiler.** The compiler MUST NOT inspect, match, or branch on:

- Property names (e.g. "call", "apply", "bind", "toString")
- Variable names (e.g. "Object", "Array", "Math", "Promise")
- Method names
- Global names
- ANY string identifier to decide what code to emit

Names are meaningless to the compiler. The compiler emits generic IR for property access, function calls, and variable lookup. It does not know and must not care what any name resolves to at runtime.

### Wrong (DO NOT DO THIS)
- `| ECall(EProperty(obj, "call"), args) ->` — matching a property name
- `| ECall(EProperty(EVar "Object", "keys"), args) ->` — matching a global + property name
- `| EVar "Math" ->` — matching a variable name
- Any pattern that inspects a string to decide compilation behavior

### Right
- Implement behavior in runtime (builtins, prelude JS code calling `__` builtins)
- Let the existing generic method dispatch in the compiler handle it
- The compiler emits the same IR regardless of what the name is

### When adding new JS features
1. Define the behavior in runtime (builtins, prelude JS code calling `__` builtins)
2. The existing generic compiler codegen handles it automatically
3. NEVER add special-case pattern matches in the compiler for specific names

DO NOT KILL THE VM - always run everything IN THE BACKGROUND with TIME AND MEMORY LIMITS. YOU KEEP KILLING THE VM

Every dotnet build, test run, gate and sweep, from any worktree, goes through `tools/heavy.sh [-t seconds] [-m GiB] <command>`, in the background. It allows four jobs at once across the whole machine, waits for free memory and forbids swap. Parallel compiles have swapped this machine to death many times; per-job limits alone do not prevent it.

## NO ABI

We do NOT follow any ABI (SysV, Windows, etc.). We have our own calling convention inside JIT code. The ONLY boundary that matters is jumping into JIT from managed (.NET) code and returning back. At that boundary we must preserve whatever registers .NET expects to survive a function call — but that's just "don't clobber the caller's registers", not "follow an ABI". Inside JIT code, we use our own conventions. Never reference or reason about "the ABI" — just think about what the managed caller needs preserved.

## THE VM BOUNDARY

The rendering engine and the JS engine live in the VM; the rendering engine is compiled through the FCS path. Only bulk-byte work stays in .NET / native (network, decoding, GPU raster, windowing, the shell). The browser does not run this way yet: the .NET build of `engine/` is a development build and a correctness oracle, not the product. A change to `engine/` must compile on the typed front-end and match .NET. See `docs/ARCHITECTURE-BOUNDARY.md`.

## Build & Test

Work status, open branches and the queue of known bugs: `docs/STATUS.md`.

- Build: `dotnet build app/App.fsproj`
- Run tests: `dotnet run --project app/App.fsproj -- --test` — runs every suite and prints a gate summary; exit 0 only when all pass.
  Baseline (exit 1, vm-pages 2026-12-06, chrome and dom-fixture on the VM since the VM became the default): sim 340/343,
  chrome 51/61, dom-fixture 9/13, storage 44/44, jsruntime 473/473. A change must not lower any of these. Known failures:
  sim: grid minmax(0, fixed), nested flex rows linear in depth, HtmlParser NULL replacement; chrome and dom-fixture: the
  VM's list in docs/RING-REMOVAL-PLAN.md (phase A status). The ring numbers (`--engine=dotnet`, until B1): chrome 59/61,
  dom-fixture 11/14.
- Execution budget: a test runner (`--test`, every `--*-test`, `-probe` and `-diag` mode) ends the process with exit 124 when one
  JIT execution runs longer than `JS_BASELINE_EXEC_TIMEOUT_MS` (default 5000; JsRuntimeTests 30000, the gate scripts 300000).
  The browser (headed, `--browse`, `--webtest`) has no budget whatever the variable says: a long page script just runs.
- JS runtime only: `-- --jsruntime-test` (473/473). Await: `-- --await-deferred-body-test` (16), `-- --await-behaviour-test` (23).
- Suspension conformance (generators, async, finally, ordinary JS): `-- --suspend-conformance-test` — 1006 cases checked against Node
  (`tools/suspend-conformance-oracle.sh`). Baseline 2026-12-06 (js-engine-gaps-3 after master 24738999): total=1061 pass=1032 xfail=29 skipped=0, exit 0, about 45 s. Cases of category
  `gc-stress` run with a collection every 4 KB and poisoning in the ordinary gate. Every case starts from a fresh runtime world;
  global object properties and declarative bindings cannot leak between cases. `JS_B4_SUSPEND_GC_STRESS=1` forces a collection at every
  suspend and resume. An xfail that starts passing fails the gate until its xfail mark is removed; see `docs/SUSPENSION-DESIGN.md`.
  The summary also prints the maximum per-case entry count of the accessor-setter overflow table: it must be 0 (the runtime image
  has no entry, `JS_RUNTIME_IMAGE_STATS=1` prints the count at capture; a case must not add one).
- Error stacks: the parser records each statement's line and column beside the AST (`Ast.StatementPositions`, keyed by
  the statement object), the lowering copies them to JsIR, and the baseline tier keeps a (code offset -> position)
  table per compiled block (`FuncTable.registerCodePositions`); nothing runs for it. Creating an Error calls
  `error_capture_stack`, which scans the stack for return addresses into those blocks (`FuncTable.describeStack`,
  10 frames) and appends V8-style `    at name (url:line:col)` lines to `stack`; beyond the innermost frame a return
  address counts only if a baseline value-stack root frame (kind -3) lies right below it (its call is running; a
  stale word of a returned call does not). The pre-built TypeErrors of a property read of null / undefined and the
  missing-global ReferenceError describe the frames at their throw (`FuncTable.lastEngineErrorFrames`, through the
  import slot `error:engine_error_frames`) and read them in their `stack` getter. Line and column are the
  statement's, not the expression's. The URL is the one `executePageScript` is given. `Events.reportError` takes the
  ErrorEvent's filename / lineno / colno from the first frame. HL-tier frames and builtins are not described.
- Tiers: page JS and every `--jsruntime-test` test run on the baseline tier. The HL/CPS tier compiles the runtime (QuoteLang) and
  is exercised for JS only by `SUSPEND_TIER=hl -- --suspend-conformance-test` (each case proved HL-compiled from the compile log;
  expectations in `HlTierExpectations`: pass=678 xfail=380 fail=0 skipped=3, exit 0, about 60 s). Generators and async functions are
  baseline-only: the HL front-end rejects them ("suspendable function on HL tier: unsupported").
- GC stress gate: `tools/gc-stress-gate.sh [interval]` (default 4096, about 5.5 minutes; 16384 about 2, 65536 about 1.5).
  It makes sure a runtime snapshot exists WITHOUT the knob, then runs the isolated conformance cases and
  `--jsruntime-test` with `JS_GC_STRESS=<bytes>` (a collection every N bytes of allocation, both tiers) and `JS_GC_POISON=1`
  (the evacuated nursery, and after a full collection the evacuated old space, is overwritten). Exit 0 = conformance identical to the unstressed gate and
  jsruntime with no failure other than the IC warm-up counter tests with the right value (the two named-write ones; a
  nursery collection keeps the inline caches, so the computed-write one no longer fails at 4096). The heap verifier runs
  in it (`JS_GC_VERIFY=16`), `tools/gc-store-lint.sh` first, and `GC_STRESS_NURSERY_KB=<kb>` sets the nursery.
  `GC_STRESS_FULL=<n>` (`JS_GC_STRESS_FULL`) makes every n-th collection a full one: a nursery collection never moves
  what is already in old space, so a stale reference to an old object (or a register not restored) shows only then.
  Green on gc-generational at 4096, 16384 and 65536, and at 16384 with 4 MiB and 1 MiB nurseries (2026-11-02).
  RED at 2048, also before the GC gap work (90f8efca): conformance `function-length-with-defaults-and-rest` and jsruntime
  `Map backed module registration stores derived class expression` fail with "Cannot read properties of undefined"; in
  trap mode a stale callee reaches `fn_apply` from `JS_b4_compileCallFromStackWord`, an object allocated just past the
  runtime image. The script's own try/catch does not catch it, and it needs the first collection near program start (for a
  730-byte script any interval from about 2168 up to the size where the first collection comes later). Not found: none of
  the statements of the case fails alone. Symbol keys are not involved (`strict v4 Symbol runtime stays jit-owned` passes).
- DOM leg: `tools/gc-stress-dom-gate.sh [interval]` (default 65536, about 2.5 minutes; 4096 about 4) runs
  `--dombridge-surface-test`, `--dombridge-network-test`, `--chrome-jsruntime-test` and `--dom-fixture-test` (on the ring and,
  with `--engine=vm`, on the VM: `GC_STRESS_DOM_ENGINES`; VM numbers in docs/RING-REMOVAL-PLAN.md) without the
  knob and with `JS_GC_STRESS` + poisoning and compares the PASS / FAIL lines one by one (these suites have known failures:
  the gate is the difference). Green at 65536. At 4096 one difference, also on master before the GC gap work (90f8efca), in two suites:
  `Scheduler-style timer callback drains hot job records within budget` gets the right values but exceeds its inline-cache
  slow-path bound (`icSlow < 512`; a collection empties every inline cache). `CHROME_TEST_FILTER=<substring>` runs one test of such a suite.
  The runtime snapshot (the JS runtime and the browser's 14 QuoteLang installers) is built by `dotnet build app/App.fsproj`
  (target RuntimeSnapshot, `App --build-runtime-snapshot`, about a minute when an assembly changed) and lives next to the
  binaries (`app/bin/Debug/net10.0/js-runtime-blv4.snap`). Its key is the module version id of every assembly there plus
  the heap geometry (js/Runtime/Snapshot.fs), not the sources or the working directory. A launch without a usable one
  compiles the runtime and prints `[snapshot] WARNING`. `-p:RuntimeSnapshot=false` skips the step: then NEVER let the
  first run after the build be a stressed one (it would write the snapshot under the knob); run
  `SUSPEND_FILTER=__no_case__ ... --suspend-conformance-test` once first (the gate scripts do).
- GC trap mode: `tools/gc-trap.sh <interval> <app args>` (e.g. `SUSPEND_PROBE=x.js tools/gc-trap.sh 1024 --suspend-conformance-test`;
  interval 0 = no forced collections, natural ones only).
  `JS_GC_POISON=2` makes the evacuated nursery (and old space) inaccessible (mprotect from the collector, Linux only; copies then start at
  the first whole page of to-space, so no object sits in an unprotected partial page), so the first READ OR
  WRITE through a pointer the collector did not update faults at the instruction that holds it; `tools/gcfault` reports the
  instruction pointer, registers, context and frame chain, and the script maps them to JIT symbols and disassembles the
  faulting function (`JS_SNAPSHOT_AUTO=0` gives symbols for runtime builtins and adapters too). `GCFAULT_ARGS=1` adds the
  first four stack arguments of each frame, `GCFAULT_RETCODE=<n>` the code before frame n's return address (a JIT caller
  without a symbol). Use this, not poisoning, to
  find the cause of a stress failure. It does not see a stale VALUE that is only moved around and stored (after the next
  collection it points at some other live object: "the slot holds another object"); for those, check the value against the
  current nursery at the store. `JS_GC_REMAT_DUMP=<function>` prints a builtin's LowIR one node per line with what the
  safepoint passes classified; `JS_GC_ROOT_TRACE_FUNC=<function>` prints the roots at each of its safepoints.
- Small-heap gate: `tools/gc-small-heap-gate.sh` (14 scripts, 4 MB heap via `JS_HEAP_SIZE_MB=4`: 256 KB nursery spaces,
  1.75 MB old spaces; cold start each, about 25 minutes). A full nursery must collect at every allocation site. A single allocation larger than the heap can hold (an
  array, a long string: AllocBytes) is allocated in old space and throws a catchable RangeError when that has no room;
  live data that does not fit in an old space, or an unchecked object that ran past the nursery, ends the process with `FATAL: JS heap out of memory: ...` (exit 134, the
  message names the site and, for an object the collector could not copy, its header words) - never a write past the heap.
- The collector is generational and copies everything it collects (js/Runtime/Builtins.fs createGcCollectBuiltin; design
  and measurements in docs/GC-RENDERING-MEASUREMENT.md, "The generational collector"). Heap: `[nursery 0][nursery 1][old 0]
  [old 1][permanent]` (default 1960 MiB, 16 MiB nursery spaces, `JS_GC_NURSERY_KB` sets them; the old spaces lie above the
  nursery). A nursery collection promotes everything live in the nursery to the old space in use and leaves the nursery
  empty; its cost is the roots, the dirty cards and what it promotes, not the old space. A full collection (old space would
  pass `GcOldLimit` = live + max(live, 32 MiB), a large object needs the room, or `Compile.forceFullCollection`: the runtime
  image is captured after one) copies everything live to the other old space and gives the evacuated one back to the
  system. A block that does not fit the nursery (`AllocBytes`) is allocated in old space (`gc_old_alloc`). Old space has
  object maps (a start bit per 8 bytes, per card the object over its first byte), so a dirty card is scanned clipped to
  itself and no object size is read from a header (array lengths change in old space). A nursery collection keeps the
  inline caches unless one caches a young value; a full one empties them. Any reference or address that is not in a
  root set is still a bug, and so is every old-to-young store without the barrier.
  Promotion and a full collection cost about 3.3 ms/MiB (graph bench, "Promotion speed" in the measurement doc). The code
  generator spills every intermediate to the frame, so the collector's hot loops are partly hand-assembled
  (js/Compile/Compile.fs `compileNativeGcTrampoline`: `gc_next_ref`, `gc_copy`, `gc_prefetch_range`, with the same conventions
  as `gc_protect_range`) and its Cheney walk handles the common kinds inline. All of it runs only with `JS_GC_VERIFY` off:
  run `GC_STRESS_VERIFY=0 tools/gc-stress-gate.sh` too (4096 and 16384), the verified runs use the general path. The heap
  is `madvise(MADV_HUGEPAGE)` (`JS_HEAP_THP=0` off). No `perf` here: `tools/gcsample` (an LD_PRELOAD SIGPROF sampler and a
  report that names JIT functions and annotates their disassembly; usage in its header) profiles JIT code.
  Write barrier: a card byte per 512 bytes and a summary byte per 2 MiB, set when a store puts a value that may be a young
  reference (tag 0, offset below `YoungLimit`) into old space. Rules:
  * Every 32- and 64-bit LowIR `Store` / `HeapStore` gets it from the code generator (`LowCodeGen.storeBarrierAfter`):
    runtime builtins, QuoteLang, the optimizing tier, the F# pack. Nothing to do in new code of those. It is left out only
    where no reference can be stored (8/16-bit, literal value or address, an address taken from the allocation pointer in
    the same node) and in the collector (`declareNoStoreBarrier`).
  * Hand-assembled code (BaselineV4, the adapters in js/Compile/Compile.fs) calls `LowCodeGen.storeBarrierBytes slot value
    tmp` after a store into a heap object, or marks the store `// gc-store: fresh` (an object it bump-allocated, no
    safepoint since), `native` (not the JS heap) or `smi`. `tools/gc-store-lint.sh` fails on any 32-bit store that does
    neither; the stress gate runs it.
  * Managed code writes only into objects it has just allocated; an allocation the nursery cannot take goes to old space
    (`Heap.AllocOld`) with its object maps. Code that tests "below the allocation pointer" to mean "an allocated object"
    is wrong now (old space lies above it): `gc_addr_to_ref`, `AllocPtrSet` (ignores an end in old space), the call
    adapters' callee checks and the in-place array growth were such places.
  `JS_GC_VERIFY=1`: after every collection the old space is walked through its object maps and every reference checked;
  promoted objects and roots that point into the nursery evacuated by the previous collection are reported too (FATAL
  reasons 6 to 9, with object, slot and value). It also checks every stack-map root: a tag-0 value in the nursery or
  old space (outside the nursery the previous collection evacuated) must start an object (FATAL reason 10, with the
  root frame, its frame pointer and return address, and the value's first words). An object this collection already
  copied (its header is the forwarding marker 7: another root reached it first) counts as an object start when its
  copy is one. On a nursery collection it also scans every shape block below the shape-scan mark and reports a
  property name in the nursery there (FATAL reason 11, with the block, the name slot and the value; see "Shape blocks"
  below). The stress gates set it.
  What keeps code safe, and how each rule is enforced:
  * Value kinds: roots are precise by construction. A LowIR register is `VReg = { Id; Kind; Source }`
    (compiler/IR/LowIR.fs): Kind Value / Ref / Int / RawAddr / Float, Source Stated (Pending until its label is built).
    Equality is by Id; one kind per Id per function. A register is a GC root exactly when its kind is Value or Ref
    (`isRootReg` in compiler/CodeGen/LowCodeGen.fs) and it is live at the safepoint; nothing else decides, and there is
    no usage inference. Every fresh-register site states a kind (`VReg.stated`, `VReg.like` for a renamed or copied
    register, `LowIR.primResult` for a primitive's result: a sized integer op an integer, an intrinsic an integer or
    float bits, a heap record a reference, a builtin its declared result kind); a label parameter takes the join of what
    its jumps pass it (`LowIR.resolvePendingKinds`). Every load states its kind (`LoadKind`, no width default): a layout
    field's (`[<Js.IR.StructLayout.TaggedValue>]` fields hold tagged values, every other integer field an integer), a
    QuoteLang marker's F# result type, a context root slot's. Above LowIR the kind is on the binder: an `Ident`
    (compiler/IR/Ident.fs) carries `Kind: ValueKind voption`, what the variable it binds holds or, on a function
    definition's name, what calls of the function return (equality, hashing and order ignore it; there is no side
    table). Front-ends state it where they make the identifier: QuoteLang from F# types (int64 / int32 / bool integers,
    `Val` / `JsHeap.Value` JS values, float raw bits, `Ptr` / `Arr` / nativeint addresses, records and tuples heap
    references; a call of a builtin or a closure is bound to an identifier stating what its F# type holds:
    `stateCallResult`, `statedJsValue`, `indirectCallResult`; a Smi is a JS value); the HL tier (JsIRToHL) states every
    identifier a JS value; the FCS front-end states binders, parameters and function names from their value shapes.
    Every pass that renames an identifier keeps it (`Ident.renamed`); a temporary a pass introduces is a renaming of
    the binder it stands for (Linearity's call results rename the continuation's parameter, CoreToCFG's temporaries
    the assigned variable or the callee, the inline-dispatch return value the function's name) or states what it
    computes (a closure call's temporary the kind its node carries: ClosureConvert, turning a call of a known local
    function into a call of its closure, puts the function's result kind on `EInternalClosureCall` /
    `EPlainClosureCall`, so a tail call stays one; a call of a function value no definition names states its result
    at the call site: FCS `closureValueCall`, QuoteLang `stateCallResult`; HLToCore's thrown value Value, CoreToCFG's
    discarded results Int: nothing reads them, LowerToLowIR's closure-table and coercion temporaries); ClosureConvert's
    closures and boxes are Ref. A box's one 32-bit slot is traced as a JS value: boxing a variable stated Int /
    RawAddr / Float that the pack does not tag (the F# pack tags raw floats) is a compile-time error. A register
    no one states a kind for is a compile-time error (`LowerToLowIR.unstated`, `LowIR.primResult`). An alias whose
    binder is stated a kind its source register does not have gets a register of its own (LowerToLowIR).
    `JS_GC_KIND_CHECK=1` (2: with definitions) or `JS_GC_VERIFY` verifies every function's kinds (one kind per
    register, none pending, consistent joins: `[gc-kind-verify]`) and the uses that need a reference: a register
    stated Int / RawAddr / Float that is live across a safepoint and is the object operand of a heap load or store,
    `x + heapBase`, an argument a builtin declares a heap reference (BuiltinMetadata.builtinRootArgMask) or an argument
    of a root parameter of a function of the program is reported; the summary at exit gives the stack-map totals.
    `JS_GC_VERIFY` also checks that every stack-map root that is a reference starts an object (reason 10).
  * Optimizing tier / runtime builtins (compiler/CodeGen/LowCodeGen.fs). Raw heap addresses are re-derived across
    safepoints ("Raw heap addresses across safepoints" - the heap base and allocation pointer read through the context
    count as such); they are RawAddr, never roots. A `try` keeps its saved registers in a root frame (the bitmap from
    the registers' kinds) and restores the root-frame chain in the handler. The live roots of each safepoint are
    computed in a pre-pass and looked up by the node being compiled (the vreg it binds and its body:
    `SafepointRootTable`), never by position. In JS code of this tier every LowJsOp slow path (`+ - * / %`, relational,
    `==`/`!=`, negate) and the getter / proxy-trap call of an inline-cache read (mono- and polymorphic) run in one frame
    (`enterJsOpSlowPath`, `icAccessorCall`): the function's root frame is published, the operands are in a counted root
    frame and are re-read from it after every call; an inline-cache read is bracketed by the function's root frame.
    Constructor operands of a packed aggregate are traced only for the fields its root mask marks (an F# `int` stored
    in an exception record is no reference). `JS_GC_RAWPTR_LINT=1 JS_SNAPSHOT_AUTO=0` prints `[gc-rawptr-lint]`
    (addresses with no known base). `JS_GC_REMAT=0` / `JS_GC_ARGS_AREA_FRAME=0` switch one rule off for comparison
    (with `JS_SNAPSHOT_AUTO=0`, or the snapshot's builtins are used as they are).
  * QuoteLang closures (compiler/QuoteLang/Compile.fs, "Raw captures"): a captured variable lives in a traced 32-bit
    environment slot, so an escaping closure that captures a variable whose F# type is not a JS value is a compile-time
    error naming both. Capture `JsHeap.int i` / `JsHeap.bool b` and untag inside. `QL_RAW_CAPTURE_REPORT=1` lists all.
  * Allocation limits. `AllocEnd` is 64 KB (an eighth of a small nursery) below the end of the nursery
    (`Context.nurseryReserveBytes`), so an allocation site that only checks "pointer below limit" (or, in hand-written
    builtins, does not check) cannot run past the heap with a small object; a collection leaves the nursery empty. Allocations of
    unbounded size (Arr.create, Str.create, Str.sub, argument lists) check their size, and after collecting check it against
    the real end. The hand-written builders of unbounded size use `allocBytes`
    (QuoteLang, AllocBytes: checked, collects, zero-filled): dyn-map growth (objDictInsert), aux arrays, property-array and
    object growth; array default stringification computes its length first (Str.create). Still a raw bump, bounded and
    unchecked on purpose (their callers do not expect a collection): the lazy `.prototype` of a function
    (objGetFunctionPrototype, under ordinary reads; about 100 bytes) and the first dyn map of an object (objDynMapSet;
    about 300 bytes), so hundreds of them in a row with no checked allocation between them eat into the reserve. A builtin
    that starts to collect needs its callers checked: a reference held across it must be stated a JS value.
  * Baseline tier (js/Compile/BaselineV4.fs). Every inline bump allocation has a limit check and a collecting slow path;
    the eval stack, env, rooted locals and `this` are in the frame's root frame; at function entry the caller-pushed
    arguments are published in an argument-area root frame (kind -2). Builtin-call words root the frame unless the builtin
    is registered no-GC.
  * Hand-assembled adapters (js/Compile/Compile.fs): "GC roots of the hand-assembled JS-call adapters". By convention: a JS
    value is read from the frame after the last call, never carried across one in a register or plain stack slot.
  * Managed code: a JS value held across a call into JIT code, or into the compiler (getting a thunk can compile it), must
    sit in the native root table: `Js.Runtime.Roots.withRoots values (fun rooted -> ...)`, where `rooted i` reads the
    current value; a copy taken out of the scope is a plain number again. By convention - except runtime initialization: the managed bootstrap
    (js/Runtime/ObjectDef.fs) keeps every object it creates in F# locals between its calls into JIT thunks, so
    `ensureJitInitialized` runs inside `Builtins.withNoCollection`: the stress knob does not lower the allocation limit in the
    scope and a collection requested inside it ends the process (`FATAL: ... no-collection scope`). Do not use the scope for
    code that runs with a page loaded. The DOM bridge exchanges handles, Smis and buffer chain ids with JIT code, not
    references; `Program.runBits` keeps the completion value in the root table across its diagnostics.
  * The runtime image (Program.fs captureRuntimeImage / cloneRuntimeImage, and the on-disk snapshot) carries the native
    tables the heap bytes index: hidden shapes and their transitions, shape transitions, accessor-setter
    overflow (`Context.captureNativeSideTables`). A world reset that rewinds ShapeCount clears the abandoned shape blocks:
    the collector treats every descriptor slot of a block below ShapeCount as a root, not only the first PropCount.
    `JS_RUNTIME_IMAGE_STATS=1` prints the counts at each capture.
  * Raw payloads. An ArrayBuffer's backing store (typed-array storage) is an array of Smi-encoded bytes created with
    `Arr.createRaw`: its header carries the raw-payload magic 0x44 (`TypedPtr.Offsets.RawPayloadMagic`), and the collector, a
    dirty-card scan and the verifier (one function, gcScanObject) read none of its elements as references; its size and copy
    are those of an array. Only Smis and zero may be stored in it. (A large backing store, 65535 elements or more, used to
    have its length word overwritten with a Smi, so the collector read eight times the array: a segmentation fault in the
    small heap.) Perf slot 178 counts the array elements the collector reads; `PROBE array-slots-scanned` prints it and a
    small-heap script's `.max-slots` file bounds it (tests/gc-small-heap/typed-arrays-hold-raw-bytes).
  * Side tables. An object's setters live in its hidden storage, which grows; the process-wide accessor-setter overflow
    table remains only for a target that is not an object or function and for a full hidden-shape table. A RegExp's
    expandos live in a plain object (null prototype) in the expando slot after its bytecode; internal properties
    (`JsHeap.internalGet` / `internalSet`: the index tables of a Map / Set with 8 keys or more) in the object's own dyn map.
    Symbol keys are `@@s<id>`: the id comes from `symbol_alloc` (a counter in a context slot), never from an address.
  * Shape blocks. A descriptor's property name is written only into a shape block created since the last collection
    (a block just taken from ShapeCount; names copied from a parent shape included), never into an existing block.
    After every collection the collector stores ShapeCount in counter slot 184 (`gcShapeScanFromSlot`, the shape-scan
    mark); a nursery collection scans the name slots of the blocks from the mark up to ShapeCount only, since the
    blocks below it can hold no young name. A full collection scans every block, and rewinding the shape table
    (`clearShapeTableRange`: a world reset, `ResetForNavigation`; the table reset) sets the mark to 0
    (`Builtins.shapeTableRewound`), so the next collection scans everything. `JS_GC_VERIFY` scans every block and
    ends the process with FATAL reason 11 on a young name below the mark. Code that writes a name into an existing
    block must call `Builtins.shapeTableRewound ()` (or this rule changes). Before the mark, every nursery collection
    read all blocks: 3.5 MB with the DOM bindings' 3492 shapes, 280 us of a 298 us median pause under
    `JS_GC_STRESS=4096` (21 us of 39 us with the mark).
- Gates on branch `gc-gaps-2` (2026-11-02): conformance total=861 pass=817 xfail=44; HL pass=403 xfail=453 skipped=5;
  --test sim 259/262, chrome 51/51, dom-fixture 10/13, storage 44/44, jsruntime 434/436; stress gate 4096, 16384, 65536
  status=0; DOM leg 65536 status=0 (4096: see the DOM leg); small-heap 11/11; test-cps 0 FAIL; FCS sweep rows=155 WRONG=0; --browse
  lobste.rs and react.dev without script errors. Trap mode (cold start, 4096): --dom-fixture-test, --dombridge-surface-test
  and --browse lobste.rs without a fault.
- FCS (F# through the JIT backend): `experiments/fcs-renderer/sweep.sh` — must report 0 WRONG.
  `experiments/fcs-renderer/repr-table.sh` breaks the `repr` rows down per (integer type, container): 304 cells, all `ok`.
  The backend is generic: F#-specific builtins, inline emitters and optimizer passes live in `compiler/FSharp/` and
  `js/FSharpRuntime/` (separate assemblies the JS engine does not reference) and are installed by the F# compiler and
  `test-cps` through `Js.Runtime.FSharpRuntimeBuiltins.install ()`. Do not add F#-specific code to the shared files.
- FCS / JS separation (`docs/ARCHITECTURE-BOUNDARY.md`, `docs/FCS-JS-SEPARATION-AUDIT.md`). JS is a pack like F#: `compiler/JavaScript`,
  installed by `ensureJitInitialized`; `Backend.install` adds to a set. `tools/lang-name-gate.py` fails if `compiler/IR` or
  `compiler/CodeGen` references a pack or a file's count of language names rises (`--update` lowers `tools/lang-names.baseline`,
  never raises it). `tools/heavy.sh ... tools/output-hash.sh <dir>` then `tools/output-hash.sh --compare <a> <b>`: code hashes
  of the runtime, the HL tier (all conformance cases) and six FCS rows, about 12 minutes; a mechanical commit must be identical.
- VM engine: the page engine. The headed browser, `--browse`, `--webtest`, `--test` (chrome, dom-fixture) and the
  `--chrome-*`, `--dombridge-*` and `--dom-fixture-test` suites run on it; `--engine=dotnet` still reaches the ring path
  (the .NET DOM) for comparison until it is removed (docs/RING-REMOVAL-PLAN.md). They need the engine image, which the
  default build makes (target EngineSnapshot; `-p:EngineSnapshot=false` skips it; a fresh checkout first needs
  `dotnet restore experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj`). Without a usable image
  they stop with `[engine-vm] ERROR` (exit 3). `BROWSER_PAGE_CONSOLE=1` puts the VM page's console on stderr.
- Run browser headed: `dotnet run --project app/App.fsproj -- <url>`
- Headless browse: `dotnet run --project app/App.fsproj -- --browse <url>`

## Visual Bug Workflow

When fixing a visual issue, you MUST verify visually before claiming it's fixed:

1. Run the browser **headed** (not `--browse`) with a relevant URL in the background:
   `dotnet run --project app/App.fsproj -- https://lobste.rs &`
2. Take a screenshot via `tools/browser-ctl.fsx` (auto-detects running instance):
   `dotnet fsi tools/browser-ctl.fsx screenshot /tmp/browser-screenshot.png`
3. Read the screenshot PNG and confirm the fix visually
4. Leave the browser running
5. Only then report the fix to the user

Do NOT claim a visual fix based solely on code analysis or passing tests.

## Control Protocol

The browser exposes a binary control protocol over named pipes (`/tmp/browser-ctl-{pid}` and `/tmp/browser-ctl-{pid}-resp`). The client library lives in `tools/browser-ctl.fsx` — an F# script that shares the protocol encoding with the server (`app/src/ControlServer.fs`).

Available commands:
- `dotnet fsi tools/browser-ctl.fsx screenshot /tmp/shot.png [--viewport] [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx navigate <url> [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx url [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx html /tmp/page.html [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx css /tmp/page.css [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx exit [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx zoom <level> [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx get-zoom [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx scroll <offset> [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx get-scroll [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx viewport [--pid PID]`

PID is auto-detected if only one browser instance is running.
