# Environment flags

## Status (2026-10-21, branch simplify-flags, not merged)

- **Task 1, environment flags: done for the JS engine, compiler, runtime and bridge; F# front-end not started.**
  370 distinct names were read by the `.fs` sources on master (eb201d71); 250 remain (120 removed).
  Not done: the 53 `JS_FSHARP_*` switches of experiments/fcs-renderer (LayoutEmit.fs `flagDefaultOn` toggles,
  LayoutIntrinsics.fs, Program.fs, TypedLower.fs) are classified KEEP and untouched: most are default-on A/B
  switches that could go, but every change there needs the hour-long FCS sweep. The LowCodeGen / LowIR A/B
  switches that test-cps runs both ways (JS_CODEGEN_*, JS_LOWIR_OPT_*) are KEEP-DOC by the "used by tests" rule;
  deleting them means deleting those test variants.
- **Task 2, dead code: done for what was found.** CpsRethrow/LRethrow (never constructed), JsIR ETypeOf /
  EInstanceOf / EIn / LBigInt, two HighLang F# field ops, the disabled Contification pass (+ its tests), the JIT
  ICGet fast path and the never-enabled polymorphic/debug ICGet branches, the poly-IC slow-path cell, modules
  StructuredV2, HostObjectRegistry, HostInterop, ExecutionDiagnostics, two builtins compiled but never called
  (string_hash_value, invalidate_validity_cell), and every private/public function left without a caller in js/,
  compiler/ (non-F#), QuoteLang and the bridge. FrameSlotOrigin and the await-OSR code were already gone.
  Not done: a search for registered QuoteLang builtins that no JS/prelude code calls (names are only visible as
  strings); orphaned engine/ modules (HostDelegates.fs, ProgramWindow.fs, WasmHost.fs) left alone (browser, not
  JS engine); docs/OSR-CANONICAL-CONTRACT.md and notes/ describe deleted designs.
- **Task 3, microbenchmark special cases: partly done.** Deleted: the global read stub cache (objStubProbe /
  objStubStoreFromIC, 2.7% on YouTube when added, no test), the property-name perf counters in obj_get_by_name /
  obj_set_prop / obj flags, the dyn-map clustering statistics (32 MB of fixed buffers), the baseline call counters
  (8 MB fixed buffer), the host-buffer counters. Measured against master (bin copies, 3 runs each, ms):
  forof4 314/316, forof60k 732/748, spread 320/323, mapforof 1055/1026, calls 1423/1424, propread 964/977,
  stringn 2305/2387, concatn 2970/2902, arrconcat 1941/1868, strincl 754/800, objassign 3268/3271,
  push 4849/4959, smethread 472/436, arrjoin 976/995, polyread (megamorphic read) 254/248 (branch/master);
  --jsruntime-test 30.6 s vs 31.3 s. Nothing outside noise.
  Kept (each has a dedicated test or is load-bearing): typeof-literal compare fast path, strict-equality miss
  fast path, Function.prototype / string-prototype method IC guards, dense array join, rest-argument frame reads
  (tied to suspension invariant I6), DataView getUint8 fast path (tested; its miss counters double as control
  flow), dyn-map IC caches (IC counter tests). Not reviewed: the remaining 2026-05-26..06-08 commits
  (DOM selector caches, custom-element caches, typed-array metadata skips, string-add fast paths).
  Left alone: `ECall(EVar "__forceMinorGC")` in BaselineV4.fs matches an identifier name (against the
  CLAUDE.md rule) but is the GC test hook many tests use; replacing it needs a runtime builtin that collects.
- **Gates, last run on 52d4351c (the commit before this doc-only commit):** --suspend-conformance-test
  total=855 pass=811 xfail=44 fail=0 exit 0; --jsruntime-test 434/436 (the two named-write IC counter tests,
  same as master); test-cps exit 0.
  Earlier, on master eb201d71 only (baseline): --test sim 259/262, chrome 51/51, dom-fixture 10/13, storage 44/44,
  jsruntime 434/436; SUSPEND_TIER=hl pass=382 xfail=465 skipped=8 exit 0.
  **Not run on this branch:** --test, SUSPEND_TIER=hl conformance, tools/gc-stress-gate.sh (16384 and 4096),
  tools/gc-stress-dom-gate.sh, the FCS sweep, --browse lobste.rs / react.dev.

Categories: KEEP-DOC = documented in CLAUDE.md, used by tools/*.sh or set by tests; KEEP = real diagnostic or configuration switch; DELETE = removed (A/B switch with one side always taken, one-off probe, microbenchmark toggle, or nothing sets it).

Counts on master: 370 names; KEEP-DOC 72, KEEP 178, DELETE 120. Now read: 250.

| Flag | Files (master) | Category | Status | What it does |
|---|---|---|---|---|
| `BROWSER_BROWSE_DISPATCH_LIFECYCLE` | BrowserApp.fs | DELETE | removed | --browse dispatched DOMContentLoaded/load; default on, nothing set it off. Always on now. |
| `BROWSER_DEBUG_DOM_SUMMARY` | BrowserApp.fs | KEEP | kept | --browse: print DOM/body summary and network log after the wait. |
| `BROWSER_DECODER_PATH` | ImageDecode.fs | KEEP | kept | Path of the external image decoder helper. |
| `BROWSER_EVENT_LOOP_HOT_MS` | BrowserDomBridge.fs | KEEP | kept | Threshold (ms) above which bridge event traces report a slow event. |
| `BROWSER_FONT_DEBUG` | FontCache.fs | KEEP | kept | Font cache debug prints. |
| `BROWSER_HOT_SCRIPT_MS` | BrowserDomBridge.fs | DELETE | removed | Threshold of the per-script builtin-counter summary (YouTube perf era); summary removed. |
| `BROWSER_HTTP_CACHE_MAX_MB` | HttpFetch.fs | KEEP | kept | HTTP disk cache size limit. |
| `BROWSER_HTTP_CACHE_MODE` | HttpFetch.fs | KEEP | kept | HTTP cache mode (off/read/record...). |
| `BROWSER_HTTP_CACHE_TARGET_MB` | HttpFetch.fs | KEEP | kept | HTTP cache eviction target. |
| `BROWSER_HTTP_CACHE_TRACE` | HttpFetch.fs | KEEP | kept | Trace HTTP cache decisions. |
| `BROWSER_HTTP_TRACE_DIR` | HttpFetch.fs | KEEP | kept | Directory for recorded HTTP traces (docs). |
| `BROWSER_HTTP_TRACE_LOG` | HttpFetch.fs | KEEP | kept | Log HTTP requests. |
| `BROWSER_HTTP_TRACE_MODE` | HttpFetch.fs | KEEP | kept | HTTP record/replay mode (docs). |
| `BROWSER_NAVIGATION_REFERER` | BrowserDomBridge.fs ChromeTests.fs HttpFetch.fs | KEEP | kept | Referer for the initial navigation (tests set it). |
| `BROWSER_TRACE_BROWSE_TIMING` | BrowserApp.fs BrowserDomBridge.fs ImageLoader.fs | KEEP | kept | --browse stage timings (docs). |
| `BROWSER_TRACE_BUILTIN_PERF` | BrowserDomBridge.fs | DELETE | removed | Per-script builtin perf-counter summary with property-name counters (YouTube perf era). |
| `BROWSER_TRACE_CMD_STATS` | BrowserApp.fs | KEEP | kept | Paint command statistics. |
| `BROWSER_TRACE_DIRTY_SOURCE` | BrowserApp.fs | KEEP | kept | Trace what marks the content dirty. |
| `BROWSER_TRACE_EVENT_LOOP_PERF` | BrowserDomBridge.fs | DELETE | removed | Per-event-loop-step builtin perf-counter summary (YouTube perf era). |
| `BROWSER_TRACE_IMAGE_CONTAINER_PAINT` | Paint.fs | DELETE | removed | One-off probe that matched one site's class names (post-thumb/post-card). |
| `BROWSER_TRACE_IMAGE_PAINT` | Paint.fs | DELETE | removed | One-off image paint trace. |
| `BROWSER_TRACE_IMAGE_TIMING` | ImageLoader.fs | KEEP | kept | Image load timings. |
| `BROWSER_TRACE_JS_METRICS` | BrowserDomBridge.fs | KEEP | kept | Per-script JS compile/exec/shape metrics. |
| `BROWSER_TRACE_LAYOUT_PROFILE` | IncrementalLayout.fs | KEEP | kept | Incremental layout profile (docs). |
| `BROWSER_VID_DECODER_PATH` | VideoDecode.fs | KEEP | kept | Path of the external video decoder helper. |
| `BROWSER_WAIT_EVENT_LOOP_BUDGET_MS` | BrowserApp.fs | KEEP | kept | --browse wait: page timer budget per pump (docs). |
| `BROWSER_WAIT_SETTLE_TICKS` | BrowserApp.fs | KEEP | kept | --browse wait: settle ticks. |
| `BROWSER_WAIT_SOON_TIMER_MS` | BrowserApp.fs | KEEP | kept | --browse wait: horizon for timers due soon. |
| `BROWSE_HEIGHT` | BrowserApp.fs | KEEP | kept | --browse viewport height override. |
| `CHROME_TEST_FILTER` | ChromeTests.fs | KEEP-DOC | kept | Runs one chrome / DOM-bridge test (CLAUDE.md). |
| `CPS_PRINT_STACK` | Program.fs | KEEP | kept | F# experiment driver: print stack on failure. |
| `DISPLAY` | X11Client.fs | KEEP | kept | X11 display (system). |
| `DOM_FIXTURE_FILTER` | DomFixtureTests.fs | KEEP-DOC | kept | Runs one DOM fixture test (test harness). |
| `JS_ALLOW_PTRACE` | BrowserApp.fs | KEEP | kept | Allow a debugger to attach (prctl PR_SET_PTRACER). |
| `JS_ASYNC_DEBUG` | BrowserApp.fs | KEEP | kept | --browse: print pending async work and microtask queue after the wait. |
| `JS_B4_EFFECT_CHECK` | BaselineV4.fs | KEEP | kept | Baseline: assert each word's value-stack effect (debug check, docs). |
| `JS_B4_STACK_CHECK` | BaselineV4.fs | KEEP | kept | Baseline: RSP / value-stack balance checks at every threaded call (SUSPENSION-DESIGN invariants). |
| `JS_B4_SUSPEND_GC_STRESS` | BaselineV4.fs | KEEP-DOC | kept | Collection at every suspend/resume (CLAUDE.md). |
| `JS_BASELINE_COMPILE_TIMER_MS` | Compile.fs | DELETE | removed | Watchdog print for slow baseline compiles; nothing set it. |
| `JS_BASELINE_COMPILE_TRACE` | Compile.fs | DELETE | removed | Prints each baseline compile; nothing set it. |
| `JS_BASELINE_DEBUG_TRACE_FTIDX` | Compile.fs | DELETE | removed | Read into a helper nothing called. |
| `JS_BASELINE_DEBUG_TRACE_LOCAL` | Compile.fs | DELETE | removed | Read into a helper nothing called. |
| `JS_BASELINE_EXEC_TIMEOUT_MS` | JsRuntimeTests.fs Program.fs | KEEP-DOC | kept | Per-script execution timeout (gate scripts). |
| `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_EXEC` | Compile.fs | DELETE | removed | JIT execution sampler (active ft / per-name counters every interval); probe. |
| `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_INTERVAL_MS` | Compile.fs | DELETE | removed | Interval of the deleted JIT execution sampler. |
| `JS_BASELINE_RUNTIME_EXEC_TRACE_JIT_SUMMARY_ONLY` | Compile.fs | DELETE | removed | Mode of the deleted JIT execution sampler. |
| `JS_BASELINE_V4` | BrowserApp.fs BrowserDomBridge.fs Compile.fs JsRuntimeTests.fs ObjectDef.fs Program.fs SuspendConformanceTests.fs | KEEP-DOC | kept | Selects the baseline tier (set by tests and the run modes). |
| `JS_BASELINE_V4_ALIGN_ASSERT` | BaselineV4.fs | DELETE | removed | int3 on misaligned RSP at threaded calls; one-off crash hunt (three copies). |
| `JS_BASELINE_V4_DEFER_BODIES` | ChromeTests.fs Compile.fs JsRuntimeTests.fs | KEEP-DOC | kept | Force deferred (lazy) function bodies on/off (tests). |
| `JS_BASELINE_V4_DEFER_BODY_THRESHOLD` | ChromeTests.fs Compile.fs JsRuntimeTests.fs | KEEP-DOC | kept | Source length from which bodies are deferred (tests). |
| `JS_BASELINE_V4_DUMP_PATH` | Compile.fs | KEEP | kept | Write a script's baseline machine code to a file. |
| `JS_BASELINE_V4_FAIL_UNSUPPORTED` | BrowserApp.fs Compile.fs JsRuntimeTests.fs Program.fs SuspendConformanceTests.fs | KEEP-DOC | kept | Fail compilation on unsupported nodes (tests). |
| `JS_BASELINE_V4_GLOBAL_IC` | BaselineV4.fs JsRuntimeTests.fs | DELETE | removed | A/B switch; global-binding ICs are always on. |
| `JS_BASELINE_V4_LAZY_FORCE_GC_IN_CALLBACK` | BaselineV4.fs JsRuntimeTests.fs | KEEP-DOC | kept | Collect inside the lazy-compile callback (tests). |
| `JS_BASELINE_V4_LAZY_TRACE` | BaselineV4.fs | DELETE | removed | Print each lazy compile; probe. |
| `JS_BASELINE_V4_MONOIC` | BaselineV4.fs JsRuntimeTests.fs | DELETE | removed | A/B switch; named-property ICs are always on. |
| `JS_BASELINE_V4_NO_STATIC_OBJ` | BaselineV4.fs | DELETE | removed | A/B switch for static object-literal shapes; always on. |
| `JS_BASELINE_V4_PREPARSE` | Compile.fs | DELETE | removed | A/B switch; background parsing of large page scripts is always on. |
| `JS_BASELINE_V4_PREPARSE_MIN_LENGTH` | Compile.fs | DELETE | removed | Tunable nothing set; constant 500 000. |
| `JS_BASELINE_V4_PREPARSE_TRACE` | Compile.fs | DELETE | removed | Preparse trace; probe. |
| `JS_BASELINE_V4_PROFILE` | BaselineV4.fs Compile.fs | KEEP | kept | Baseline compile-phase profile (bench scripts in scripts/). |
| `JS_BASELINE_V4_PROFILE_NODES` | BaselineV4.fs | DELETE | removed | Per-AST-node emitted-byte statistics (microbenchmark era). |
| `JS_BASELINE_V4_PROFILE_NODE_INCLUSIVE` | BaselineV4.fs | DELETE | removed | Option of the deleted node statistics. |
| `JS_BASELINE_V4_PROFILE_NODE_LIMIT` | BaselineV4.fs | DELETE | removed | Option of the deleted node statistics. |
| `JS_BASELINE_V4_PROFILE_NODE_SORT` | BaselineV4.fs | DELETE | removed | Option of the deleted node statistics. |
| `JS_BASELINE_V4_STACK_CACHE` | BaselineV4.fs JsRuntimeTests.fs | KEEP-DOC | kept | Baseline top-of-stack register cache, off by default (tests run it). |
| `JS_BASELINE_V4_TRACE_CALL_COUNTS` | BaselineV4.fs | DELETE | removed | Call counters by kind/argc/site (8 MB fixed buffer); microbenchmark era. |
| `JS_BASELINE_V4_TRACE_CALL_COUNTS_FILTER` | BaselineV4.fs | DELETE | removed | Option of the deleted call counters. |
| `JS_BASELINE_V4_TRACE_CALL_COUNTS_TOP` | BaselineV4.fs | DELETE | removed | Option of the deleted call counters. |
| `JS_BASELINE_V4_TRACE_CALL_SITE` | BaselineV4.fs | DELETE | removed | Record call-site ids for TypeError diagnostics; probe. |
| `JS_BASELINE_V4_TRACE_CALL_SITE_FT` | BaselineV4.fs | DELETE | removed | Filter of the deleted call-site map. |
| `JS_BASELINE_V4_TRACE_CALL_SITE_INDEX` | BaselineV4.fs | DELETE | removed | Filter of the deleted call-site map. |
| `JS_BASELINE_V4_TRACE_CALL_SITE_MAP` | BaselineV4.fs | DELETE | removed | Print call-site map at compile time; probe. |
| `JS_BASELINE_V4_TRACE_EXEC` | BaselineV4.fs | DELETE | removed | Statement-level execution trace callbacks; probe. |
| `JS_BASELINE_V4_TRACE_EXEC_FTIDX` | BaselineV4.fs | DELETE | removed | Filter of the deleted exec trace. |
| `JS_BASELINE_V4_TRACE_EXEC_KIND` | BaselineV4.fs | DELETE | removed | Filter of the deleted exec trace. |
| `JS_BASELINE_V4_TRACE_EXEC_MAP` | BaselineV4.fs | DELETE | removed | Site map of the deleted exec trace. |
| `JS_BASELINE_V4_TRACE_EXEC_MAP_MAX` | BaselineV4.fs | DELETE | removed | Option of the deleted exec trace. |
| `JS_BASELINE_V4_TRACE_EXEC_MAP_SITE` | BaselineV4.fs | DELETE | removed | Filter of the deleted exec trace. |
| `JS_BASELINE_V4_TRACE_EXEC_RUNTIME` | BaselineV4.fs | DELETE | removed | Runtime print of the deleted exec trace. |
| `JS_BASELINE_V4_TRACE_EXEC_SITE` | BaselineV4.fs | DELETE | removed | Filter of the deleted exec trace. |
| `JS_BASELINE_V4_TRACE_EXPR_FT` | BaselineV4.fs | DELETE | removed | Expression-level exec trace filter; probe. |
| `JS_BASELINE_V4_TRACE_EXPR_STMT_SITE` | BaselineV4.fs | DELETE | removed | Expression-level exec trace filter; probe. |
| `JS_BASELINE_V4_TRACE_FRAME` | BaselineV4.fs | DELETE | removed | Print frame layout of each compiled function; probe. |
| `JS_BASELINE_V4_TRACE_FUNC_BODY` | Compile.fs | DELETE | removed | Function-table debug info with first statement; probe. |
| `JS_BASELINE_V4_TRACE_FUNC_BODY_DUMP_DIR` | Compile.fs | DELETE | removed | Dump function bodies to a directory; probe. |
| `JS_BASELINE_V4_TRACE_FUNC_BODY_FT` | Compile.fs | DELETE | removed | Filter of the deleted function-body dump. |
| `JS_BASELINE_V4_TRACE_FUNC_BODY_IDS` | Compile.fs | DELETE | removed | Filter of the deleted function-body dump. |
| `JS_BASELINE_V4_TRACE_FUNC_MAP` | Compile.fs | DELETE | removed | Print ft index -> function map; probe. |
| `JS_BASELINE_V4_TRACE_GLOBAL_NAME` | BaselineV4.fs | DELETE | removed | Global read value trace by name; probe. |
| `JS_BASELINE_V4_TRACE_GLOBAL_RUNTIME` | BaselineV4.fs | DELETE | removed | Global read value trace; probe. |
| `JS_BASELINE_V4_TRACE_HOIST` | BaselineV4.fs | DELETE | removed | Hoisting trace; probe. |
| `JS_BASELINE_V4_TRACE_LAYOUT_FTIDX` | BaselineV4.fs | DELETE | removed | Function layout dump; probe. |
| `JS_BASELINE_V4_TRACE_METHOD_NAME` | BaselineV4.fs | DELETE | removed | Method-call value trace by name; probe. |
| `JS_BASELINE_V4_TRACE_METHOD_RUNTIME` | BaselineV4.fs | DELETE | removed | Method-call value trace; probe. |
| `JS_BASELINE_V4_TRACE_RAW_CALL` | BaselineV4.fs | DELETE | removed | Already removed; only a guard that failed when it was set. |
| `JS_BASELINE_V4_TRACE_REST_FTIDX` | BaselineV4.fs | DELETE | removed | Rest-array trace; probe. |
| `JS_BASELINE_V4_TRACE_SITE_MARKERS` | BaselineV4.fs | DELETE | removed | Per-statement site markers for diagnostics; probe. |
| `JS_BRIDGE_ASYNC_READY_WAIT_MS` | BrowserDomBridge.fs | KEEP | kept | Bridge: wait for ready async host events (ms). |
| `JS_BRIDGE_ASYNC_YIELD_PENDING_MS` | BrowserDomBridge.fs | KEEP | kept | Bridge: yield while host events are pending (ms). |
| `JS_BRIDGE_DEBUG` | BrowserApp.fs Compile.fs | DELETE | removed | Two debug prints (script count, DOM bridge); probe. |
| `JS_BRIDGE_DISPATCH_LIFECYCLE` | BrowserDomBridge.fs | KEEP | kept | Bridge: dispatch lifecycle events in the bridge drain (docs). |
| `JS_BRIDGE_DRAIN_AFTER_EACH_SCRIPT` | BrowserDomBridge.fs | KEEP | kept | Bridge: drain the event loop after each page script. |
| `JS_BRIDGE_LIFECYCLE_DRAIN_BUDGET_MS` | BrowserDomBridge.fs | KEEP | kept | Bridge lifecycle drain budget. |
| `JS_BRIDGE_LIFECYCLE_DRAIN_ROUNDS` | BrowserDomBridge.fs | KEEP | kept | Bridge lifecycle drain rounds. |
| `JS_BRIDGE_TIMER_CALLBACK_HOT_MS` | BrowserDomBridge.fs ChromeTests.fs | KEEP-DOC | kept | Threshold for long timer callbacks (tests). |
| `JS_BRIDGE_TRACE_TICK_ERRORS` | BrowserDomBridge.fs | KEEP | kept | Print errors swallowed in bridge ticks. |
| `JS_BROWSER_ANNOTATE_DUMP_EXCEPTION` | BrowserApp.fs | DELETE | removed | Rewrote Closure's _._DumpException(e) calls in page scripts; YouTube probe. |
| `JS_BROWSER_DEBUG` | BrowserApp.fs BrowserDomBridge.fs ObjectDef.fs | KEEP | kept | General browser/bridge debug prints. |
| `JS_BROWSER_DUMP_SCRIPTS` | BrowserDomBridge.fs | KEEP | kept | Write every page script to a directory. |
| `JS_BROWSER_FORCE_YT_MEDIA_CAPABILITIES` | BrowserDomBridge.fs | DELETE | removed | YouTube-specific injected JS. |
| `JS_BROWSER_POST_SCRIPT_FILE` | BrowserApp.fs | KEEP | kept | Run a JS file after the page scripts. |
| `JS_BROWSER_PRE_SCRIPT_FILE` | BrowserApp.fs | KEEP | kept | Run a JS file before the page scripts (docs). |
| `JS_BROWSER_PRINT_PROBES` | BrowserApp.fs BrowserDomBridge.fs | DELETE | removed | Printed probe: console lines and ran the YouTube DOM-state probe. |
| `JS_BROWSER_PROBE_CALL_WRITEEMBED` | BrowserDomBridge.fs | DELETE | removed | YouTube probe option. |
| `JS_BROWSER_PROBE_FORCE_DEFAULT_BASE_SD` | BrowserDomBridge.fs | DELETE | removed | YouTube probe option. |
| `JS_BROWSER_TRACE_ASYNC_THROW` | BrowserDomBridge.fs | DELETE | removed | Injected a setTimeout wrapper to trace async throws; probe. |
| `JS_BROWSER_TRACE_GLOBALS` | BrowserDomBridge.fs | KEEP | kept | Print chosen window properties before/after each script. |
| `JS_BROWSER_TRACE_GLOBAL_SLOTS` | BrowserDomBridge.fs | DELETE | removed | Only printed "raw slot inspection disabled". |
| `JS_BROWSER_TRACE_SCRIPT_DOM` | BrowserDomBridge.fs | KEEP | kept | Trace script-element DOM changes. |
| `JS_BROWSER_TRACE_SHAPE_TRANSITIONS` | BrowserDomBridge.fs | KEEP | kept | Per-script shape transition profile. |
| `JS_BROWSER_TRACE_TYPEERROR_DIAG` | BrowserDomBridge.fs | KEEP | kept | Report TypeError diagnostics (property, reason) per script. |
| `JS_BROWSER_TRACE_YT_APP_CREATE` | BrowserDomBridge.fs | DELETE | removed | YouTube-specific injected instrumentation (~1000 lines of JS). |
| `JS_BROWSER_TRACE_YT_FETCH_FLOW` | BrowserDomBridge.fs | DELETE | removed | YouTube-specific injected instrumentation. |
| `JS_BROWSER_TRACE_YT_UMP_SOURCE` | BrowserDomBridge.fs | DELETE | removed | Rewrote YouTube's base.js with logging; probe. |
| `JS_BUILTIN_COMPILE_PROFILE` | BuiltinRegistry.fs Builtins.fs Compile.fs | KEEP | kept | Runtime builtin compile timings. |
| `JS_BUILTIN_COUNTERS` | BrowserApp.fs BrowserDomBridge.fs Program.fs | KEEP | kept | Enable builtin perf counters and print them at exit (IC/dyn-map breakdown). |
| `JS_CODEGEN_ASCII_PRED_BRANCH` | LowCodeGen.fs LowCodeGenLocalRaTests.fs | KEEP-DOC | kept | LowCodeGen A/B, both paths tested by test-cps. |
| `JS_CODEGEN_CALL_ROOT_FRAMES` | LowCodeGen.fs LowCodeGenGcBitmapTests.fs | KEEP-DOC | kept | LowCodeGen A/B, tested by test-cps. |
| `JS_CODEGEN_DIRECT_CALL_REG_ARGS` | LowCodeGen.fs LowCodeGenLocalRaTests.fs | KEEP-DOC | kept | LowCodeGen A/B, tested by test-cps. |
| `JS_CODEGEN_DIRECT_COMPARE_BRANCH` | LowCodeGen.fs LowCodeGenLocalRaTests.fs | KEEP-DOC | kept | LowCodeGen A/B, tested by test-cps. |
| `JS_CODEGEN_DIRECT_COMPARE_BRANCH_W32` | LowCodeGen.fs LowCodeGenLocalRaTests.fs | KEEP-DOC | kept | LowCodeGen A/B, tested by test-cps. |
| `JS_CODEGEN_DIRECT_PRIM_BRANCH` | LowCodeGen.fs LowCodeGenLocalRaTests.fs | KEEP-DOC | kept | LowCodeGen A/B, tested by test-cps. |
| `JS_CODEGEN_FUNC_TRACE` | LowCodeGen.fs | DELETE | removed | Printed each function name before codegen; probe. |
| `JS_CODEGEN_INLINE_MULTILABEL_ENTRY` | LowCodeGen.fs LowCodeGenLocalRaTests.fs | KEEP-DOC | kept | LowCodeGen A/B, tested by test-cps. |
| `JS_CODEGEN_LIVE_CALLER_SAVES` | LowCodeGen.fs LowCodeGenGcBitmapTests.fs LowCodeGenLocalRaTests.fs | KEEP-DOC | kept | LowCodeGen A/B, tested by test-cps. |
| `JS_CODEGEN_LOCAL_RA` | LowCodeGen.fs LowCodeGenLocalRaTests.fs | KEEP-DOC | kept | LowCodeGen local register allocation A/B, tested by test-cps. |
| `JS_CODEGEN_MAY_GC_TRACE` | LowCodeGen.fs | KEEP | kept | GC analysis dump: which functions may collect. |
| `JS_CODEGEN_PARAM_ROOT_TRACE` | LowCodeGen.fs | KEEP | kept | GC analysis dump: parameter root masks. |
| `JS_CODEGEN_PHASE_TRACE` | LowCodeGen.fs | KEEP | kept | Report slow codegen phases per function. |
| `JS_CODEGEN_PHASE_TRACE_MS` | LowCodeGen.fs | KEEP | kept | Threshold of the phase trace. |
| `JS_CODEGEN_PRUNE_EXN_CHAIN_SLOT` | LowCodeGen.fs LowCodeGenLocalRaTests.fs | KEEP-DOC | kept | LowCodeGen A/B, tested by test-cps. |
| `JS_CODEGEN_RAW_PRIVATE_UNION_TAG` | FSharpCodeGen.fs LowCodeGenFSharpAggregateTests.fs | KEEP-DOC | kept | F# codegen A/B, tested by test-cps. |
| `JS_CODEGEN_RETURN_ROOT_TRACE` | LowCodeGen.fs | KEEP | kept | GC analysis dump: return roots. |
| `JS_COMPILE_IR_TIMING` | Compile.fs | KEEP | kept | Optimizing-tier compile phase timings. |
| `JS_CPS_CONTIFY` | Pipeline.fs | DELETE | removed | Enabled the contification pass, off by default and never set; pass and tests deleted. |
| `JS_CPS_CONTIFY_TRACE` | Pipeline.fs | DELETE | removed | Trace of the deleted contification pass. |
| `JS_CPS_DIAG_ICGET_RANGE` | CpsEmit.fs | DELETE | removed | Printed CPS nodes in a hard-coded counter range; probe. |
| `JS_CPS_ENTRY_TRACE` | LowCodeGen.fs | DELETE | removed | mmap'd ring of function entries in /tmp; crash hunt. |
| `JS_CPS_ENV_DEFAULT_REGRESSION_MUST_BE_UNSET` | FSharpSetConstructorBench.fs | KEEP | kept | F# experiment bench guard (experiments/fcs-renderer). |
| `JS_CPS_OPTIMIZE` | Pipeline.fs Program.fs | KEEP | kept | CPS optimizer on/off (set by the F# compiler driver modes). |
| `JS_CPS_OPT_ADMIN` | CpsOptimize.fs Program.fs | KEEP | kept | CPS pass toggle (set by the F# compiler driver modes). |
| `JS_CPS_OPT_CLEANUP` | CpsOptimize.fs Program.fs | KEEP | kept | CPS pass toggle (F# driver modes). |
| `JS_CPS_OPT_FOLD_BRANCHES` | CpsOptimize.fs Program.fs | KEEP | kept | CPS pass toggle (F# driver modes). |
| `JS_CPS_OPT_FORWARD` | CpsOptimize.fs Program.fs | KEEP | kept | CPS pass toggle (F# driver modes). |
| `JS_CPS_OPT_INLINE` | CpsOptimize.fs Program.fs | KEEP | kept | CPS pass toggle (F# driver modes). |
| `JS_CPS_OPT_INLINE_MAX_NODES` | CpsOptimize.fs | DELETE | removed | Tunable nothing set; constant 80. |
| `JS_CPS_OPT_MAX_ITERATIONS` | CpsOptimize.fs Program.fs | KEEP | kept | CPS fixpoint iterations (F# driver modes). |
| `JS_CPS_OPT_MIN_ITERATION_PROGRESS` | CpsOptimize.fs | DELETE | removed | Tunable nothing set; constant 32. |
| `JS_CPS_OPT_MULTI_INLINE` | CpsOptimize.fs Program.fs | KEEP | kept | CPS pass toggle (F# driver modes). |
| `JS_CPS_OPT_MULTI_INLINE_MAX_NODES` | CpsOptimize.fs | DELETE | removed | Tunable nothing set; constant. |
| `JS_CPS_OPT_MULTI_INLINE_MAX_TOTAL_NODES` | CpsOptimize.fs | DELETE | removed | Tunable nothing set; constant. |
| `JS_CPS_OPT_MULTI_INLINE_MAX_USES` | CpsOptimize.fs | DELETE | removed | Tunable nothing set; constant. |
| `JS_CPS_OPT_PRIM_DCE` | CpsOptimize.fs Program.fs | KEEP | kept | CPS pass toggle (F# driver modes). |
| `JS_CPS_OPT_PRUNE_PARAMS` | CpsOptimize.fs Program.fs | KEEP | kept | CPS pass toggle (F# driver modes). |
| `JS_CPS_OPT_TRACE` | CpsOptimize.fs Pipeline.fs | KEEP | kept | CPS optimizer statistics. |
| `JS_CPS_OPT_UNUSED_CONTS` | CpsOptimize.fs Program.fs | KEEP | kept | CPS pass toggle (F# driver modes). |
| `JS_CPS_PHASE_TRACE` | Pipeline.fs | KEEP | kept | CPS pipeline phase timings. |
| `JS_CPS_PHASE_TRACE_MS` | Pipeline.fs | KEEP | kept | Threshold of the CPS phase trace. |
| `JS_CPS_PRECFG_TIMING` | Pipeline.fs | KEEP | kept | Pre-CFG phase timings. |
| `JS_CPS_TRACE` | Pipeline.fs | KEEP | kept | CPS pipeline trace. |
| `JS_CPS_WHOLE_PROGRAM` | LowIROptimizeTests.fs Program.fs | KEEP-DOC | kept | Whole-program CPS (F# driver modes, test-cps). |
| `JS_DEBUG_ADDR` | BuiltinRegistry.fs Compile.fs | DELETE | removed | Map one crash address to a label at code registration; superseded by JS_PERFMAP + tools/gc-trap.sh. |
| `JS_DEBUG_BATCH_BUILTIN_ADDRS` | Compile.fs | DELETE | removed | Builtin batch address dump; crash hunt. |
| `JS_DEBUG_BATCH_BUILTIN_LABELS` | Compile.fs | DELETE | removed | Builtin batch label dump; crash hunt. |
| `JS_DEBUG_BATCH_CRASH_ADDR` | Compile.fs | DELETE | removed | Crash address mapping; crash hunt. |
| `JS_DEBUG_BATCH_CRASH_REL` | Compile.fs | DELETE | removed | Crash offset mapping; crash hunt. |
| `JS_DEBUG_BUILTIN_ADDRS` | BuiltinRegistry.fs | DELETE | removed | Builtin address dump; crash hunt. |
| `JS_DEBUG_BUILTIN_LABELS` | BuiltinRegistry.fs | DELETE | removed | Builtin label dump; crash hunt. |
| `JS_DEBUG_CONSOLE_POS` | Compile.fs Program.fs | DELETE | removed | Printed the console buffer position; probe. |
| `JS_DEBUG_IC_SLOW_PATH` | Compile.fs | DELETE | removed | IC slow-path compile dump with a hard-coded crash offset. |
| `JS_DEBUG_LOWIR_FILE` | LowCodeGen.fs | KEEP | kept | Output file of the per-function LowIR dump. |
| `JS_DEBUG_LOWIR_FUNC` | LowCodeGen.fs | KEEP | kept | Dump the LowIR of matching functions. |
| `JS_DEBUG_OBJ_SET_PROP` | Compile.fs | DELETE | removed | obj_set_prop compile dump with a hard-coded crash offset. |
| `JS_DEBUG_SINGLE_BUILTIN_CRASH_ABSREL` | Compile.fs | DELETE | removed | Crash offset mapping; crash hunt. |
| `JS_DEBUG_SINGLE_BUILTIN_CRASH_REL` | Compile.fs | DELETE | removed | Crash offset mapping; crash hunt. |
| `JS_DEBUG_SINGLE_BUILTIN_NAME` | Compile.fs | DELETE | removed | Crash offset mapping; crash hunt. |
| `JS_DEBUG_TWU_FUNC_RANGES` | LowCodeGen.fs | DELETE | removed | Throw-with-unwind site ranges per function; probe. |
| `JS_DEBUG_VREG_MAP_FUNC` | LowCodeGen.fs | KEEP | kept | Print register/stack assignment of one function. |
| `JS_DIRECT_OPTIMIZING` | Compile.fs SuspendConformanceTests.fs | KEEP-DOC | kept | Direct optimizing-tier entry (suspend conformance harness). |
| `JS_DISABLE_GC_TRAMPOLINE` | Compile.fs | DELETE | removed | Ran without a collector; nothing set it. |
| `JS_DOM_RING_TRACE` | BrowserDomBridge.fs DomCommandRing.fs | KEEP | kept | DOM command ring trace. |
| `JS_DUMP_IR_CODE_PREFIX` | Compile.fs | KEEP | kept | Dump optimizing-tier code and labels. |
| `JS_DUMP_IR_LINEARITY_PRETTY` | Compile.fs | KEEP | kept | Dump linearity IR. |
| `JS_DUMP_IR_LOWIR` | Compile.fs | KEEP | kept | Dump LowIR. |
| `JS_DUMP_MAIN_CODE_PREFIX` | Compile.fs | KEEP | kept | Dump main-module code and labels. |
| `JS_DUMP_MAIN_LINEARITY` | Compile.fs | DELETE | removed | Raw %A dump, duplicate of JS_DUMP_MAIN_LINEARITY_PRETTY. |
| `JS_DUMP_MAIN_LINEARITY_PRETTY` | Compile.fs | KEEP | kept | Dump main-module linearity IR. |
| `JS_DUMP_MAIN_LOWIR` | Compile.fs | KEEP | kept | Dump main-module LowIR. |
| `JS_DYNMAP_STATS` | BrowserDomBridge.fs | DELETE | removed | Dyn-map clustering statistics (32 MB of fixed buffers, per-insert instrumentation); YouTube perf era. |
| `JS_FAIL_ENVGET_WITHOUT_ENV` | JsRuntimeTests.fs LowerToLowIR.fs | KEEP-DOC | kept | Fail on env reads without an env (tests). |
| `JS_FNAPPLY_TRACE` | Builtins.fs | DELETE | removed | fn_apply flight recorder in /tmp; every JS-call adapter tested its slot on each dispatch. |
| `JS_FSHARP_CHAR_PREDICATE_BUILTINS` | LayoutIntrinsics.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_DICTIONARY_TRACE` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_ENTRY_BINDING_TIMING` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_ENTRY_SOURCE_DCE` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_ENTRY_SOURCE_DCE_DETAIL` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_ENTRY_SOURCE_DCE_TIMING_MS` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_ENTRY_SOURCE_DCE_TRACE` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_ENTRY_TIMING` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_ENTRY_TOPLEVEL_DCE` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_EXPAND_PROJECT_REFERENCES` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_FAST_ITERATION` | HighLangOptimize.fs Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_FAST_LIST_FIELDS` | LayoutEmit.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_FAST_PACKED_FIELDS` | LayoutEmit.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_FAST_PRIVATE_IMMUTABLE_STRING_FIELDS` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_FAST_PRIVATE_RECORD_SMI_FIELDS` | LayoutEmit.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_FAST_STRING_BUILTINS` | LayoutIntrinsics.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_IDENTITY_LOG` | TypedFrontend.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_IMMEDIATE_NULLARY_UNIONS` | LayoutEmit.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_INLINE_CHAR_PREDICATES` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_INLINE_F64_SLOTS` | LayoutEmit.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LAYOUT_BENCH_TRACE` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LITERAL_STRING_MAP_DISPATCH` | LayoutIntrinsics.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LITERAL_STRING_MAP_EQ_LIT` | LayoutIntrinsics.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LITERAL_STRING_MAP_HELPER` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LOCAL_FUNCTION_RETURN_SHAPES` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LOCAL_FUNCTION_SHAPES` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LOCAL_FUNCTION_SHAPES_TRACE` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LOCAL_NUMERIC_PARAM_SHAPES` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LOCAL_SHAPE_MAX_ITERS` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_LOWER_PROFILE` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_PRIVATE_UNION_CASE_TESTS` | LayoutEmit.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_RAW_FLOAT_INTRINSICS` | LayoutIntrinsics.fs Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_SCC_FUNCTION_GROUPS` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_STATIC_STRING_PAIR_SET_MATCH` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_STATIC_STRING_STRING_OPTION_MATCH` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_STRING_EQ_LIT_BUILTINS` | LayoutIntrinsics.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_STRING_EQ_LIT_MAX_INLINE` | LayoutIntrinsics.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_STRING_EQ_LIT_VALUE_BUILTIN` | LayoutIntrinsics.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_STRING_EQ_LOWER_LIT_BUILTIN` | LayoutIntrinsics.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_STRING_PREFIX_SUFFIX_LIT_BUILTINS` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_STRING_PREFIX_SUFFIX_LIT_MAX_INLINE` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_TOP_FUNCTION_SHAPES` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_TOP_SHAPE_MAX_ITERS` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_TOP_SHAPE_OBS_TIMING_MS` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_TRYPARSE_MATCH_FAST` | Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_TYPED_ALL_DIAGNOSTICS` | TypedFrontend.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_TYPED_COLLECT_GAPS` | TypedLower.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_TYPED_FRONTEND` | TypedLower.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_TYPED_TRACE_EXN` | TypedLower.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_TYPED_TRACE_SPECS` | TypedLower.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_UNCHECKED_PRIVATE_RECORD_SMI_GET` | LayoutEmit.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_UNCHECKED_PRIVATE_RECORD_SMI_SET` | LayoutEmit.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_FSHARP_UNCHECKED_STRING_BUILTINS` | LayoutEmit.fs Program.fs | KEEP | kept | F# front-end experiment switch (experiments/fcs-renderer, compiler/FSharp); out of scope here: a change needs the hour-long FCS sweep. |
| `JS_GC_ARGS_AREA_FRAME` | LowCodeGen.fs | KEEP-DOC | kept | GC rule switch (CLAUDE.md). |
| `JS_GC_FAULT_LIB` | Heap.fs | KEEP-DOC | kept | Fault handler library for GC trap mode (tools/gc-trap.sh). |
| `JS_GC_HEAPNODE_REFS` | LowCodeGen.fs | KEEP-DOC | kept | GC rule switch (CLAUDE.md). |
| `JS_GC_KNOWNREFS` | LowCodeGen.fs | KEEP-DOC | kept | GC rule switch (CLAUDE.md). |
| `JS_GC_POISON` | Builtins.fs Heap.fs | KEEP-DOC | kept | Poison / protect the evacuated semispace (CLAUDE.md, gates). |
| `JS_GC_RAWINT` | LowCodeGen.fs | KEEP-DOC | kept | GC rule switch (CLAUDE.md). |
| `JS_GC_RAWPTR_LINT` | LowCodeGen.fs | KEEP-DOC | kept | Raw-pointer / unrooted lint (CLAUDE.md). |
| `JS_GC_REMAT` | LowCodeGen.fs | KEEP-DOC | kept | GC rule switch (CLAUDE.md). |
| `JS_GC_REMAT_DUMP` | LowCodeGen.fs | KEEP-DOC | kept | Builtin LowIR safepoint dump (CLAUDE.md). |
| `JS_GC_ROOT_TRACE_FUNC` | LowCodeGen.fs | KEEP-DOC | kept | Roots at each safepoint of a function (CLAUDE.md). |
| `JS_GC_SITE_TRACE` | LowCodeGen.fs | DELETE | removed | Recorded GC site ids; its only reader was the deleted JIT heap trace. |
| `JS_GC_STRESS` | Builtins.fs | KEEP-DOC | kept | Collection every N bytes (CLAUDE.md, gates). |
| `JS_HEAP_SIZE_MB` | Heap.fs Program.fs | KEEP-DOC | kept | Heap size (small-heap gate). |
| `JS_HL_INLINE_MAX_NODES` | HighLangOptimize.fs HighLangOptimizeTests.fs | KEEP-DOC | kept | HL inliner limit (test-cps). |
| `JS_HL_LOWERCASE_LITERAL_TESTS` | HighLangOptimize.fs HighLangOptimizeTests.fs | KEEP-DOC | kept | HL pass toggle (test-cps). |
| `JS_HL_OPT_MAX_PASSES` | HighLangOptimize.fs | KEEP | kept | HL optimizer passes (F# fast-run script). |
| `JS_HL_OPT_TIMING` | HighLangOptimize.fs | KEEP | kept | HL optimizer timings. |
| `JS_IC_SLOT_TRACE` | BaselineV4.fs | DELETE | removed | Printed every named-write IC slot allocation; probe. |
| `JS_JIT_IC_CONSERVATIVE` | LowCodeGen.fs | DELETE | removed | Default on; the fast-path ICGet emitter it disabled had an unresolved crash. Fast path, and the never-enabled polymorphic/debug ICGet branches, deleted. |
| `JS_JSIR_HL_FRONTEND` | Compile.fs | KEEP | kept | Test-only override: JsIR->HL front-end without the baseline tier (A2 harness). |
| `JS_LAZY_DEBUG_BODY_PREFIX` | Compile.fs | DELETE | removed | Read into a helper nothing called. |
| `JS_LAZY_DEBUG_DUMP_PREFIX` | Compile.fs | DELETE | removed | Read into a helper nothing called. |
| `JS_LAZY_DEBUG_RETURN_UNDEFINED_FTIDX` | Compile.fs | DELETE | removed | Made chosen lazy functions return undefined; bisection probe. |
| `JS_LAZY_DEBUG_TRACE_FTIDX` | Compile.fs | DELETE | removed | Read into a helper nothing called. |
| `JS_LAZY_DEBUG_TRACE_LOCAL` | Compile.fs | DELETE | removed | Read into a helper nothing called. |
| `JS_LAZY_STRICT_INIT_REACHABLE` | Compile.fs | DELETE | removed | Default on, nothing set it off. |
| `JS_LAZY_THRESHOLD` | BaselineV4.fs Compile.fs JsRuntimeTests.fs Program.fs | KEEP-DOC | kept | Lazy compilation threshold (tests, level runner). |
| `JS_LAZY_USE_LOW_SNAPSHOT` | Compile.fs Program.fs | KEEP-DOC | kept | Lazy LowIR snapshot (level tests set it). |
| `JS_LINEAR_CPS_CSE` | LowIROptimizeTests.fs LowerToLowIR.fs | KEEP-DOC | kept | Linear CPS CSE toggle (test-cps). |
| `JS_LINEAR_FSHARP_AGG` | FSharpLinearPasses.fs LinearCpsOptimizeTests.fs | KEEP-DOC | kept | F# aggregate linear pass (test-cps). |
| `JS_LINEAR_FSHARP_AGG_TRACE` | FSharpLinearPasses.fs | KEEP | kept | Trace of that pass. |
| `JS_LOWIR_INLINE_DIRECT` | LowIROptimize.fs LowIROptimizeTests.fs | KEEP-DOC | kept | LowIR inliner toggle (test-cps). |
| `JS_LOWIR_INLINE_DIRECT_MAX_NODES` | LowIROptimize.fs | DELETE | removed | Tunable nothing set; constant 24. |
| `JS_LOWIR_INLINE_ONESHOT` | LowIROptimizeTests.fs LowerToLowIR.fs Program.fs | KEEP-DOC | kept | LowIR one-shot inline toggle (F# driver modes, test-cps). |
| `JS_LOWIR_INLINE_SIMPLE_DIRECT` | LowIROptimize.fs LowIROptimizeTests.fs | KEEP-DOC | kept | LowIR toggle (test-cps). |
| `JS_LOWIR_OPTIMIZE` | LowIROptimize.fs Program.fs | KEEP | kept | LowIR optimizer on/off (F# driver modes). |
| `JS_LOWIR_OPT_BOOL_LABEL_PARAMS` | LowIROptimize.fs LowIROptimizeTests.fs | KEEP-DOC | kept | LowIR pass toggle (test-cps). |
| `JS_LOWIR_OPT_BYTE_ARRAY_LANES` | FSharpLowIRPasses.fs LowIROptimizeTests.fs | KEEP-DOC | kept | LowIR pass toggle (test-cps). |
| `JS_LOWIR_OPT_CSE` | LowIROptimize.fs LowIROptimizeTests.fs Program.fs | KEEP-DOC | kept | LowIR pass toggle (test-cps, F# driver). |
| `JS_LOWIR_OPT_EXPOSE_COMPARE_BRANCH` | LowIROptimize.fs LowIROptimizeTests.fs | KEEP-DOC | kept | LowIR pass toggle (test-cps). |
| `JS_LOWIR_OPT_FOLD_BRANCHES` | LowIROptimize.fs Program.fs | KEEP | kept | LowIR pass toggle (F# driver modes). |
| `JS_LOWIR_OPT_FSHARP_AGG_FIELD_FORWARD` | LowIROptimize.fs LowIROptimizeTests.fs | KEEP-DOC | kept | LowIR pass toggle (test-cps). |
| `JS_LOWIR_OPT_JUMP_LABELS` | LowIROptimize.fs LowIROptimizeTests.fs | KEEP-DOC | kept | LowIR pass toggle (test-cps). |
| `JS_LOWIR_OPT_LITERAL_ATOMS` | LowIROptimize.fs LowIROptimizeTests.fs | KEEP-DOC | kept | LowIR pass toggle (test-cps). |
| `JS_LOWIR_OPT_PRIM_DCE` | LowIROptimize.fs Program.fs | KEEP | kept | LowIR pass toggle (F# driver modes). |
| `JS_LOWIR_OPT_SIGN_CLEAN` | LowIROptimize.fs LowIROptimizeTests.fs | KEEP-DOC | kept | LowIR pass toggle (test-cps). |
| `JS_LOWIR_OPT_SMI_FIELD_UPDATE` | FSharpLowIRPasses.fs LowIROptimizeTests.fs | KEEP-DOC | kept | F# LowIR pass toggle (test-cps). |
| `JS_LOWIR_OPT_SMI_REPACK` | FSharpLowIRPasses.fs LowIROptimizeTests.fs | KEEP-DOC | kept | F# LowIR pass toggle (test-cps). |
| `JS_LOWIR_OPT_TRACE` | LowIROptimize.fs | KEEP | kept | LowIR optimizer statistics. |
| `JS_MANAGED_BOUNDARY_STRICT` | ChromeTests.fs DomFixtureTests.fs JsRuntimeTests.fs SuspendConformanceTests.fs | DELETE | removed | Nothing read it; tests set it everywhere. Removed from the tests. |
| `JS_MANAGED_BOUNDARY_TRACE` | ManagedBoundary.fs | KEEP | kept | Managed/JIT boundary trace. |
| `JS_MICROTASK_DEBUG` | Compile.fs | DELETE | removed | Microtask drain count print; probe. |
| `JS_PARSER_PROFILE` | Parser.fs | KEEP | kept | Parser timings. |
| `JS_PERFMAP` | BrowserApp.fs BrowserDomBridge.fs Compile.fs Program.fs | KEEP-DOC | kept | perf map of JIT symbols (tools/gc-trap.sh). |
| `JS_PERFMAP_INTERVAL_MS` | BrowserApp.fs | KEEP | kept | Periodic perf-map dump interval. |
| `JS_QUOTELANG_THUNK_PROFILE` | BrowserDomBridge.fs | KEEP | kept | QuoteLang thunk install timings. |
| `JS_REGEX_MAX_DEPTH` | BuiltinRegistry.fs | KEEP | kept | Regex backtracking depth limit. |
| `JS_REGEX_STEP_LIMIT` | BuiltinRegistry.fs | KEEP | kept | Regex step limit. |
| `JS_RUNTEST_RESET_WORLD` | BrowserApp.fs Program.fs | KEEP | kept | Reset the world between run-test scripts (bench scripts). |
| `JS_RUNTIME_IMAGE_STATS` | Program.fs | KEEP-DOC | kept | Native table counts at image capture (CLAUDE.md). |
| `JS_RUN_TRACE_TYPEERROR_DIAG` | Program.fs | KEEP | kept | TypeError diagnostic for --run. |
| `JS_SHAPE_STATS` | Compile.fs | KEEP | kept | Shape table statistics. |
| `JS_SNAPSHOT_ALLOW_STALE` | Snapshot.fs | KEEP | kept | Load a snapshot whose key does not match (perf A/B harness, F# fast-run). |
| `JS_SNAPSHOT_AUTO` | Program.fs | KEEP-DOC | kept | Automatic runtime snapshot (CLAUDE.md, gates). |
| `JS_SNAPSHOT_LOAD` | Program.fs | KEEP | kept | Explicit snapshot to load (perf harness). |
| `JS_SNAPSHOT_RELOC_DEBUG` | Snapshot.fs | KEEP | kept | Snapshot relocation report. |
| `JS_SNAPSHOT_REPO_ROOT` | Program.fs | KEEP | kept | Repository root for the snapshot source key. |
| `JS_SNAPSHOT_SAVE` | Program.fs | KEEP | kept | Explicit snapshot path to save (perf harness). |
| `JS_SSA_LIVE_PHI_MIN_BLOCKS` | SSA.fs | DELETE | removed | Tunable nothing set; constant 20000. |
| `JS_STUB_CACHE_OFF` | Builtins.fs | DELETE | removed | Kill switch of the global read stub cache; the stub cache itself was deleted (task 3). |
| `JS_TRACE` | CpsOptimize.fs | DELETE | removed | Generic alias of JS_CPS_OPT_TRACE. |
| `JS_TRACE_BOOTSTRAP_API` | BrowserDomBridge.fs | DELETE | removed | Gated the report of swallowed surface install failures; now always reported. |
| `JS_TRACE_BRIDGE_EVENT_PERF` | BrowserDomBridge.fs | KEEP | kept | Bridge event timings. |
| `JS_TRACE_BRIDGE_LIFECYCLE` | BrowserDomBridge.fs | KEEP | kept | Bridge lifecycle steps. |
| `JS_TRACE_BRIDGE_TICK` | BrowserDomBridge.fs | KEEP | kept | Bridge tick trace. |
| `JS_TRACE_BRIDGE_TIMER` | BrowserDomBridge.fs | KEEP | kept | Bridge timer trace. |
| `JS_TRACE_BRIDGE_TIMER_CALLBACK` | BrowserDomBridge.fs | KEEP | kept | Timer callback trace. |
| `JS_TRACE_BUILTIN` | Compile.fs | DELETE | removed | Dumped HL/CPS/LowIR of one builtin to /tmp; superseded by JS_GC_REMAT_DUMP / JS_DEBUG_LOWIR_FUNC. |
| `JS_TRACE_BUILTIN_REGISTRATION` | BuiltinRegistry.fs Compile.fs | DELETE | removed | Printed every builtin registration; probe. |
| `JS_TRACE_CLOSURE_CALL_META` | LowerToLowIR.fs | DELETE | removed | Closure call-metadata print; probe. |
| `JS_TRACE_COMPILE_SOURCE` | Compile.fs | DELETE | removed | Printed a preview of each compiled source; probe. |
| `JS_TRACE_CORETOCFG_FUNC` | CoreToCFG.fs | DELETE | removed | CoreToCFG closure trace; probe. |
| `JS_TRACE_DOM_QUERY_TIMING` | BrowserDomBridge.fs | KEEP | kept | DOM query timings. |
| `JS_TRACE_FETCH_PRIMITIVES` | BrowserDomBridge.fs | KEEP | kept | Fetch bridge trace. |
| `JS_TRACE_FETCH_REQUEST_SUMMARY` | HttpFetch.fs | KEEP | kept | Fetch request summary. |
| `JS_TRACE_FETCH_RESPONSE_SUMMARY` | BrowserDomBridge.fs | KEEP | kept | Fetch response summary. |
| `JS_TRACE_FN_APPLY_BAD` | Compile.fs | KEEP-DOC | kept | Describe a bad fn_apply callee (its callback is a snapshot target a jsruntime test checks). |
| `JS_TRACE_FORCE_GC` | Compile.fs | DELETE | removed | forceMinorGcForTesting print; probe. |
| `JS_TRACE_JIT_HEAP` | Compile.fs | DELETE | removed | Heap state print around JIT runs; probe. |
| `JS_TRACE_MEDIA` | BrowserDomBridge.fs | KEEP | kept | Media bridge trace. |
| `JS_TRACE_MODERN_DOM` | BrowserDomBridge.fs | KEEP | kept | DOM bridge trace. |
| `JS_TRACE_MODERN_DOM_STATS` | BrowserDomBridge.fs | KEEP | kept | DOM bridge statistics. |
| `JS_TRACE_RUNPAGESCRIPT_TIMING` | Program.fs | KEEP | kept | runPageScript timings. |
| `JS_TRACE_TEST_REPORT_SURFACE` | BrowserDomBridge.fs | DELETE | removed | Gated the report of a swallowed install failure; now always reported. |
| `JS_TRACE_WS_PRIMITIVES` | BrowserDomBridge.fs | KEEP | kept | WebSocket bridge trace. |
| `PATH` | Program.fs | KEEP | kept | System PATH (decoder lookup). |
| `QL_RAW_CAPTURE_REPORT` | Compile.fs | KEEP-DOC | kept | QuoteLang raw capture report (CLAUDE.md). |
| `SUSPEND_ALL_RUN` | SuspendConformanceTests.fs | KEEP-DOC | kept | Suspend conformance harness option. |
| `SUSPEND_CASE_TIMEOUT_S` | SuspendConformanceTests.fs | KEEP-DOC | kept | Suspend conformance per-case timeout (gate scripts). |
| `SUSPEND_CATEGORY` | SuspendConformanceTests.fs | KEEP-DOC | kept | Suspend conformance category filter. |
| `SUSPEND_FILTER` | SuspendConformanceTests.fs | KEEP-DOC | kept | Suspend conformance filter (CLAUDE.md, gate scripts). |
| `SUSPEND_FROM` | SuspendConformanceTests.fs | KEEP-DOC | kept | Start from case N (CLAUDE.md). |
| `SUSPEND_FULL_ERRORS` | SuspendConformanceTests.fs | KEEP-DOC | kept | Full error text (gate scripts). |
| `SUSPEND_ONLY` | SuspendConformanceTests.fs | KEEP-DOC | kept | Run only named cases. |
| `SUSPEND_PROBE` | SuspendConformanceTests.fs | KEEP-DOC | kept | Run probe files (CLAUDE.md). |
| `SUSPEND_RESET` | SuspendConformanceTests.fs | KEEP-DOC | kept | Reset engine per case (gate scripts). |
| `SUSPEND_RUN_SKIPPED` | SuspendConformanceTests.fs | KEEP-DOC | kept | Run skipped cases. |
| `SUSPEND_TIER` | SuspendConformanceTests.fs | KEEP-DOC | kept | Tier selection for the conformance gate (CLAUDE.md). |
| `TRACE_CC` | ClosureConvert.fs | KEEP | kept | Closure conversion trace. |
| `TRACE_CC_PROGRESS` | ClosureConvert.fs | KEEP | kept | Closure conversion progress. |
| `TRACE_CC_TIMING` | ClosureConvert.fs | KEEP | kept | Closure conversion timings. |
| `TRACE_CC_TIMING_MS` | ClosureConvert.fs | KEEP | kept | Threshold of the closure conversion timings. |
| `VID_TRACE_DECODE` | VideoDecode.fs | KEEP | kept | Video decode trace. |
| `WAYLAND_DISPLAY` | BrowserApp.fs Main.fs WaylandClient.fs | KEEP | kept | Wayland display (system). |
| `XDG_RUNTIME_DIR` | WaylandClient.fs | KEEP | kept | Wayland socket dir (system). |
