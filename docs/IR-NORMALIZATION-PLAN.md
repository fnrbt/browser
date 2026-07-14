# IR Normalization & FCS-CPS Full-Library Plan

Date: 2026-07-04. Branch: spec-compliance-experimental.
Two threads: (1) normalize/simplify the shared IR pipeline + make JsIR actually canonical;
(2) compile the whole layout library (engine/ ~26k LOC + ../text ~17k LOC) via fcs-cps at near-.NET perf.

## Verdict on the JSIR-canonical philosophy

The philosophy (JsIR = canonical rep both BaselineV4 and CPS consume; OSR state deterministically
derived from JsIR) is correct — it is the bytecode-canonical architecture of V8/JSC/SpiderMonkey.
Implementation is half-realized:

- FOLLOWED: BaselineV4 consumes JsIR.Program directly (BaselineV4.fs:10, Compile.fs:7203-7238).
  JsIRFrameState is a single canonical safepoint derivation. The await-resume descriptor path
  derives state from JsIR (Compile.fs:4624-4632).
- VIOLATED: the live CPS tier compiles the AST via JsToHL (Compile.fs:6720,6756); JsIRToHL is
  flag-gated (JS_BASELINE_USE_JSIR) and incomplete (no generators/with/IC-seeding/const-fold).
  Live CPS path seeds zero JsIR frame metadata (Compile.fs:566-573); await state reconstructed
  from backend SSA names (CpsEmit.fs:79-140). JsIR nodes carry NO stable ids — SiteIds derived
  by walk-order counting; baseline OSR ids correlated to them by positional cursors
  (BaselineOsr.fs:63,103-109); locals matched alphabetically by name (BaselineV4.fs:9341-9355).
- Tier-up does not exist: HotLoopPoint never registered, no deopt. Only await-suspension OSR
  is real.
  ⚠ CORRECTION (2026-07-14): the earlier claim here that "the activation counter is written
  but never read (FuncTable.fs:52)" is WRONG. That counter is not a per-function tier-up
  counter — it is a single GLOBAL lazy-compile-activation diagnostic with three live readers:
  the `__compiledCount` JS builtin (Compile.fs, exercised by tests/compat/
  test_baseline_lazy_fn_array_probe.js) and the `[hot-script]` trace in BrowserDomBridge.
  It is lazy-compilation infrastructure, not tier-up vocabulary. Do not delete it.
- Reconciliation tax ≈ 3-4k lines: descriptorJsIrForAwaitSite (Compile.fs:3740-4167) + resume
  continuation lifting (~4168-4560) + FrameState.fs cursor/queue layer + ~10 hand-copied JsIR walks.

## Workstream A — make JsIR actually canonical

- A1. Stable ids stamped at construction in JsAstToJsIR (SiteId/function/scope ids as node fields).
  JsIRFrameState reads instead of re-derives. Baseline registers OSR points BY SiteId; CPS looks
  up same id. Delete positional cursors + FrameState.fs queue layer.
- A2. Finish JsIRToHL, flip default, delete JsToHL (~3.5k lines). Gaps: generators (port
  compileGeneratorFunction, L), yield* (JsAstToJsIR.fs:632 collapses EYieldStar→EYield — real bug),
  with (S), general for-in/of targets (M), shape pre-registration + IC seeding (L), const-fold
  options (M), fallback catches JsIRToHL.UnsupportedJsIrToHl (S). Differential: full suite with
  JS_BASELINE_USE_JSIR=1 green before deletion.
- A3. One frame-layout derivation for both tiers keyed by SiteId; delete alphabetical name matching.
- A4. Collapse await-resume descriptor machinery: resume continuation = compile(JsIR, entry=SiteId).
  Compile.fs:3729-4900 (~1170 lines) shrinks to a small function.
- A5. One generic JsIR traversal replacing ~10 hand-maintained walks (JsIRFrameState.fs ×7, JsIR.fs ×3).
- A6. Real minimal tier-up: per-function counter checked in baseline prologue → CPS-compile →
  FuncTable swap on next call. No loop-OSR initially; no deopt while CPS tier is non-speculative.
  Delete dead vocabulary otherwise (HotLoopPoint, compileProgramWithTierUpRegistration no-op).

## Workstream B — shrink the mid/back IR stack (38.5k lines, 8 IRs, ~350 ctors, 3 optimizers)

- B1. Pure deletions (~4.2k lines, near-zero risk):
  - Legacy chain: LinearCps.fs (354), BlockCps.fs (476), BlockCpsToLowIR.fs (240),
    LinearCodeGen.fs (868), CpsPipeline.fs (294), CpsPipelineTest.fs (~522), FunctionDemo.fs
    (investigate callers first), dead half of LowIR.fs (lines 507-1045, LinearCps→LowIR lowerer).
  - BoxingDecision.fs (no-op, BoxingDecision.fs:175-178) + wire-ins Pipeline.fs:79,120,295,313.
    (Sound exception-safety boxing gets rewritten fresh when F# try/with needs it.)
  - NOT in B1: Contification.fs (B6 decision), CoreUniquify.fs (needs HLUniquify iterative first).
- B2. Call kinds & branch kinds become fields, not constructors. Call ctors today:
  HL 6 → Core 9 → CfgIR 10 → Cps 7 → LExpr 7 → LowIR 5. One Call node + CallKind/ABI field.
  Kills case-explosion (SSA.fs 36×, Linearity ClosureCall 191×, LowIROptimize JsCall 88×).
  Same for IfJsBool/IfRawBool re-declared in 5 IRs.
- B3. Eliminate LExpr IR. Linearity.fs (6,039) = CpsExpr clone (+LLetDup/LDrop) + third optimizer
  (~1,360 lines) + ~600 lines real linearization. Dup/Drop as CPS annotations or emitted in
  LowerToLowIR; optimizer passes folded into CpsOptimize/LowIROptimize. Two optimizers, not three.
- B4. Typed Builtin enum replacing `type Builtin = string` (Types.fs:126). Kills BuiltinMetadata
  string-classification (1,878 lines), 115 string match arms in LowCodeGen, colon-suffix
  args parsed via Substring (LowCodeGen.fs:8549). Merge the two SemanticDomain enums
  (HighLang.fs:128-136 vs BuiltinMetadata.fs:9-15 + bridge HighLang.fs:301-308); collapse the
  5 copy-pasted domain-validation boilerplates into one generic module.
- B5. One LowCodeGen emission backend (converge on JIT-direct-CFG, split at LowCodeGen.fs:11663);
  typed frame/register accessors replacing 242 raw R12/R13/RBP+offset refs.
- B6. Flag hygiene: 150 env flags, 55 opt toggles, ~27 default-ON never flipped — delete branches,
  keep master switches. Contification: move before CoreToCFG (where it can work) or delete.

- B7. ClosureConvert normalization (added 2026-07-06, from the boxing-fixpoint work): replace
  the incremental BoxAccum machinery (rewriteChain/rewritePrefix/branch-guard hoisting,
  ~200+ lines of per-shape back-propagation that has already missed TSeq-stmts and loop-init
  shapes) with an up-front boxing pre-pass per function body (mutated ∩ captured-by-escaping,
  computable before rewriting — ScopeMutations already exists); the convert-level fixpoint
  then becomes a single pass and the 2×-main-rewrite compile cost disappears. Also: fix
  isThisParam matching parameter NAMES ("this"/"thisArg_"/"arrowThis" — an opaque-names
  violation); make validator failures report a bounded context instead of nested try/with
  re-dumping the whole program at every recursion level (the multi-MB error dumps).
- B8. Ident freshness API (added 2026-07-06): Ident.gen is a namespace tag, NOT a fresh-name
  minter — same prefix = same ident. This already caused sibling-let aliasing in JsIRToHL
  (fixed locally with a counter) and Linearity mints `env_`+name / OSR temps the same way.
  Provide a real fresh-ident API (or stamped idents — overlaps A1's stable-ids work) and
  audit all gen-name emitters; forbid bare Ident.gen for temps.
- B9. Suite teardown crashes (hygiene): --jsruntime-test exits 134 / dombridge 139 AFTER all
  results print; masked for months behind pipe exit codes. Root-cause once (GC/teardown
  class) so process exit codes become trustworthy gates again.

A2-tail specifics (before JsToHL deletion can land): move JsToHL.allocICSlot (used by
HlIcSeed AND BaselineV4.fs~2552) and JsToHL.getFuncExprJsName (used via
LowerToLowIR.lookupFuncExprJsName, Compile.fs~4620) to a neutral home; extend HlIcSeed
coverage to function bodies once the fast-path ICGet crash is root-caused
(JS_JIT_IC_CONSERVATIVE follow-up — fast path currently disabled for ALL JIT-direct ICGets);
make HLUniquify iterative so CoreUniquify (the self-described temporary safety net) can be
deleted.

Target end state: ~5 IRs (JsIR → HL → Core/CFG/SSA → CPS → LowIR), 2 optimizers, ~22-25k lines.

## Workstream C — performance (what A+B unlock)

- JS latency: function-entry tier-up (A6) — baseline everything fast, CPS only what's hot.
- Compile time: fewer rewrites (~16→~10), no ctor case-explosion, one less full-tree copy;
  plus F#-side decision trees + separate compilation. Target full-engine compile <30s.
- Code quality: early contification, join-point normalization, uniform inlining via CallKind field.
- Discipline: structural changes behavior-neutral, gated by checksum suites; perf claims A/B'd
  (YT timing, layout bench).

## F# / fcs-cps thread (summary; details in conversation of 2026-07-04)

- P1 Normalize: shared compileHLModule driver; split 43.7k-line FSharpLayoutCompiler/Program.fs
  into Frontend/Shapes/Intrinsics/Harness.
- P2 Typed-tree front-end: FCS ParseAndCheckProject → FSharpExpr; symbols not name-strings;
  decision-tree match compilation; monomorphize from typed instantiations. Shadow-mode vs old
  front-end with checksum oracle, then delete old lowering.
- P3 Core library in F# compiled by own pipeline (List/Map(AVL)/Set/Option/Seq-subset/sprintf/
  ResizeArray/Dictionary/HashSet/StringBuilder/lazy); intrinsics shrink to <~30 symbol-keyed prims.
- P4 Representation: typed field layouts (raw float64 inline — layout is float-dominant),
  [<Struct>] records unboxed (text stack hot path), element-typed arrays, ResizeArray off JS
  arrays, string/StringBuilder builtins, fix GC crash (CSS 500-iter exit 139), remove IntValue
  fallback.
- P5 Optimizer completion: contify pre-CoreToCFG, join points, scalar replacement through
  branches, size-budgeted inliner, spill-slot coalescing (114KB frame bug), separate compilation
  + per-module cache.
- P6 Milestones: M1 parsers ≥80% .NET; M2 cascade+layout ≥70%; M3 compile the whole ../text stack
  (Unicode.Core byte-trie, Bidi.Core w/ BidiConformance, OpenType.Core, Shaper.Core w/ compare
  suite, Text.Engine) + real FontCache, delete FSharpFontCacheStub — boundaries shrink to byte
  ingestion (fonts, ucd.dat) + rasterization; M4 Paint→DrawOp display-list hash parity ≥80%;
  M5 end-to-end ≥90% .NET, compile <30s.

## Sequencing

B1 → A2 → A1/A3/A4 (one logical OSR-contract change) → B2 → B3 → B4/B5, with A6+B6 slotted in.
F# thread: P1 → P2 → P3 → P4∥P5 → P6, running against the simplified stack.

## Verification protocol

- Build: `timeout 900 dotnet build app/App.fsproj` (background, tail output only).
- Tests: `timeout 2400 dotnet run --project app/App.fsproj -- --test` with FILTERED capture.
  Current baselines (2026-07-05, dirty spec branch — see spec-branch-test-baseline memory):
  layout 258/262 (4 known spec-WIP fails), storage 44/44, --jsruntime-test 11-12 FAIL lines
  (in-progress await-OSR WIP), --sim-jsruntime-test standalone 355/383, dombridge suites
  long broken. Suites exit 134/139 AFTER results print (pre-existing teardown crashes) —
  read counts, not process exit. NEVER run unbounded; never kill the VM.
- JsIR differential (A2): full suite with JS_BASELINE_USE_JSIR=1.
- FCS checksums: html/css parser parity, broad layout 304093, shallow parts 154099800001092.
- Perf: YT latency A/B for JS changes; layout bench for F# changes.

## Status log

- [x] B1 pure deletions — DONE 2026-07-04. Deleted (~4,150 lines): LinearCps.fs, BlockCps.fs,
  BlockCpsToLowIR.fs, LinearCodeGen.fs, CpsPipeline.fs, CpsPipelineTest.fs, FunctionDemo.fs,
  BoxingDecision.fs (+3 identity wire-ins in Pipeline.fs), LowIR.fs dead half (505-1045),
  test-cps/BlockCpsTests.fs. compiler+js+app build clean (0 errors).
  Side fix: app/src/Sim/JsRuntimeTests.fs had 10 stale `LClosureCall` refs from the tree's
  uncommitted Linearity rename (LClosureCall→LJs/LInternal/LFSharpClosureCall) — app build was
  broken BEFORE B1; renamed (walkers now match all 3 variants).
  PRE-EXISTING test failures observed on this tree (NOT caused by B1 — B1's only live-path edit
  is removal of identity BoxingDecision calls, downstream of all failure sites):
  - layout suite 258/262 (flex baseline, tab-size, table baseline, CSS math typed args) —
    engine/Cascade.fs+CssParser.fs have uncommitted in-progress spec work
  - js-bridge setup error: "ClosureConvert invariant failed: stale read of boxed var
    'eventClass_4548$1'" (invariant from committed 3f84e6c7; ClosureConvert.fs has 316
    uncommitted lines in-progress) + --dombridge-* suites long broken (see memory)
  - jit-codegen-funcs 100/115
- [x] UNBLOCK: ClosureConvert stale-boxed-var invariant (2026-07-04). The tree's in-progress
  BoxAccum propagation missed TSeq stmts rewritten before a deep tail term forces boxing
  (thin-DOM `eventClass` read at ThinDomRuntime.fs:692) — every bridge-dependent test failed
  at setup with multi-MB error dumps (nested validator try/with re-dumps whole program per level).
  FIX: boxing fixpoint at ClosureConvert.convert — re-rewrite original Main with late boxes
  pre-seeded + allocated once at top; converges when a round discovers nothing; validation
  deferred to converged term (group-level validate removed; coverage kept via
  allBoxingsThisRound union). [CC-FIXPOINT] trace under TRACE_CC=1.
  VERIFIED: invariant gone from --dombridge-jsruntime-test (was 2 hits); full --test now
  COMPLETES (was: killed at 40min): layout 258/262 (same 4 pre-existing), storage 44/44,
  test-cps 0 FAIL (after fixing B1 leftover: SsaDeadPhiTests stmtReads usage of deleted
  BoxingDecision — dropped the moot boxingRejectsLegacy check), JS boxing repros correct.
  Sim 43/49 + await-OSR failures under attribution (fixpoint-engagement trace).
  ATTRIBUTION RESULT: [CC-FIXPOINT]=0 across the whole --jsruntime-test battery — the fixpoint
  never engages there; round-0 path is byte-identical to pre-fix rewriting, so the remaining
  ~10 failures (promise surface afterthen/done/ready/boom, await-OSR stale catch pop,
  perf-counter-suffix expectations) are the tree's in-progress await-OSR/Linearity WIP, not
  regressions. Two of the failures were stale TEST predicates vs the WIP's IR migration and
  were fixed in-session: (1) 10× LClosureCall refs → LJs/LInternal/LFSharp variants;
  (2) linearityContainsBuiltin matched only legacy LBuiltin — now uses Linearity.BuiltinName
  (covers LSemanticBuiltin) → 3 fn_apply-detection tests flipped to PASS (43/49 sim expected
  to improve). Liveness of the TRACE_CC plumbing proven separately on the dombridge compile.
- [x] B-consolidation: semantic-domain boilerplate + enum merge (B4 first slice) — DONE
  2026-07-04 (executed via Codex CLI). New compiler/IR/SemanticDomains.fs = single shared enum
  (union kept: WasmSemantics/MachineSemantics preserved) + one generic validator; BuiltinMetadata
  returns shared enum; bridge builtinMetadataSemanticDomain deleted; 5 per-IR validation
  boilerplates now call the shared helper; builtin-constructor triples left (different node
  types per IR — genuinely not unifiable). VERIFIED independently: builds 0 err ×3, test-cps 0
  FAIL, dombridge invariant 0, jsruntime FAIL-set byte-identical to the 12-line pre-existing
  baseline (NB: baseline is 12, not 11 as first recorded).
- [ ] B6 flag cleanup (JS_LINEAR_* always-on)
- [~] A2 JsIRToHL completion items — IN PROGRESS 2026-07-04/05 (via Codex + in-session fixes).
  DONE: fallback exception unification (UnsupportedJsIrToHl caught in lazy → JsToHL fallback);
  SWith lowering (differential PASS 2041=2041 on .tmp/a2-tests/with-statement.js); assignment
  targets for non-simple lvalues; STRUCTURAL FIX (in-session): lowerStmtListWithTopLevelReturn
  lowered every top-level stmt against a dummy Undefined continuation — all top-level Lets
  scoped nothing, any cross-statement var use unbound → now threads the real continuation
  (control: top-level var reassign now works on JsIR path; app gates stay 12 FAIL/0 invariant).
  Also fixed missed WithScopes field at JsIRToHL.fs:416.
  REVERTED: Codex's baselineCompilerEnabled simplification (dropped useBaselineJIT — set at
  runtime by builtin-access paths) — regressed app jsruntime 12→30 FAILs; restored disjunction.
  RESOLVED IN-SESSION (2026-07-05): the differential harness flushed out FIVE distinct
  JsIRToHL/front-end bugs, all fixed + verified (all probes p1-p28 + 3 a2-tests differential OK):
  1. Top-level continuation threading (lowerStmtListWithTopLevelReturn lowered each stmt
     against dummy Undefined — Lets scoped nothing).
  2. Same bug in loop-init (lowerLoopExpr initExpr) — plain `for(var i=...)` loops were
     broken on the jsir path (never differentially tested before).
  3. Ident.gen does NOT mint fresh idents ((name,ns) tag only) — every same-prefix temp in
     JsIRToHL was THE SAME ident; sibling lets aliased after linearization
     ([{q:7},{q:8}] → both elements = second object). Added fresh-counter minter; all 30
     temp sites converted. JsToHL dodges this by numbering temp NAMES manually.
  4. Top-level vars/functions were lowered as lexical Lets — must be globalThis properties
     (JS semantics + oracle behavior); closures capturing them crashed
     ("capture 'o' could not be lowered"); now isLexical-routed to JsPropSet(globalThis).
  5. Method/plain calls emitted direct HL.JsCall(callee, this::args) — only compiled JS
     closures honor that; native builtin adapters (e.g. Object.assign fold adapter) read
     user args from the arg window and saw `this` as arg0 (assign copied onto Object
     itself, explaining r.a=5/t untouched). Now lowered via fn_apply(callee, this, argsArr)
     like JsToHL. (IC/direct-call fast paths return with the A2 IC-seeding work.)
  Harness infra added: js CLI `--print-hl-jsir` mode; JS_JSIR_HL_FRONTEND=1 test-only
  override (probe gate + routing) so plain `--baseline --run` engages JsIR→HL without
  repurposing shared predicates. Harness: .tmp/a2-tests/*.js numeric results,
  JS_BASELINE_USE_JSIR=1 JS_JSIR_HL_FRONTEND=1 --baseline --run; engagement marker
  "[jsir] using JsIR baseline path", fallback marker "[jsir] fallback".
  Codex A2 follow-up run was stopped mid-investigation (no edits).
  MUTATION-PROOF DONE (2026-07-05): SSwitch temporarily broken → graceful fallback
  ("[jsir] fallback"=1, correct result 20); reverted → engaged=2, fallback=0, differential OK.
  FINAL GATES after the whole batch: app jsruntime FAIL 12→11 (one pre-existing failure FIXED
  — the await-descriptor path consumes JsIRToHL, so the front-end fixes propagated);
  dombridge ClosureConvert invariant 0. A2 SMALL-GAP BATCH CLOSED.
  GENERATORS DONE (2026-07-05, via Codex, independently verified on fresh binaries):
  JsIR.EYieldStar added (collapse fixed); JsIRToHL generator state machine (direct yields,
  returns, dynamic yield* delegation, .return, throw-into-generator); bogus fixed
  __generatorState path removed. Oracle = node (no in-repo CLI route runs generators — the
  direct optimizing entry bails by design). 5 gen-*.js differential tests green vs node,
  engaged, zero fallback; existing 3 tests still green; gates 11 FAIL / invariant 0.
  NOTE for spec tracker: engine `with` diverges from spec on BOTH front-ends
  (with(o){x=x+1} writes outer x not o.x: engine 2041 vs node 1042) — pre-existing engine
  semantics, not a front-end issue.
  IC SEEDING + CONST-FOLD PARITY DONE (2026-07-05, via Codex, verified fresh-binary):
  new js/Compile/HlIcSeed.fs = front-end-agnostic HL pass (idempotent, reuses
  JsToHL.allocICSlot + IC metadata layout); seeds JsNewObject/static-shape reads; main-body
  loop reads rewritten to ICGet. JsIRToHL.CompileOptions added (allowGlobalConstFold is a
  documented no-op for the JsIR shape — non-lexicals read live globalThis). icbench: IC-on
  4.31s vs IC-off 4.71s (codex), 3.6s on verify box; value 5200000 correct; full
  differential suite green; gates 11 FAIL / invariant 0.
  ⚠ FOLLOW-UP (perf): codex hit crashes in fast-path IC emission for function bodies,
  fixed a scoped-label lookup bug, and set LowCodeGen `useConservativeJitICGet = true` —
  ALL JIT-direct ICGet emission (default front-end included) now takes the stub-cache slow
  path. Likely perf-neutral (inline-MIC measured no-win on YT; slow path hits the landed
  stub cache) but must be re-scoped or root-caused before YT latency work. Fast-path code
  is still present behind the flag.
  NOTE: gate suites exit 134 (jsruntime, SIGABRT) / 139 (dombridge, SIGSEGV) AFTER all
  results print — previously masked by pipe exit codes all session; dombridge segfaults
  documented pre-existing (see dombridge-test-broken memory). Not attributed to any change
  in this effort; counts/content stable throughout.
  DEFAULT FLIP LANDED (2026-07-05, via Codex): JsIR front-end is now the DEFAULT for the
  HL/CPS tier; JS_FORCE_JSTOHL=1 escape hatch; JS_BASELINE_USE_JSIR forcing removed from
  js/Program.fs + BrowserApp.fs (env still accepted as no-op). Verified on normal build:
  differential 11/11 green, browse smoke renders (browse-initial.png 29,644B), layout
  258/262 = EXACT baseline (codex's reported 256 was its sandbox --artifacts-path build),
  storage 44/44, ZERO "[jsir] fallback" occurrences across app suite + browse — the
  fallback punch list is EMPTY.
  ⚠ OPEN REGRESSION (task in flight): await-resume DESCRIPTOR pipeline (always-JsIRToHL,
  installBaselineAwaitResumeContinuations) now throws Linearity "Variable r_N already
  consumed (no copies left)" during BaselineOsr descriptor materialization → app
  --sim-jsruntime-test aborts (134) mid-battery; knob bisection (SEED=0 / FORCE_JSTOHL /
  IC_CONSERVATIVE=0) does NOT clear it — trigger is the fn_apply-or-globals HL shape
  crossing the descriptor slicing/lifting machinery (pre-dates those shapes). Descriptor
  tests were green pre-fn_apply. Env gates added: JS_HL_IC_SEED=0, JS_JIT_IC_CONSERVATIVE=0.
  DESCRIPTOR "already consumed" ROOT-CAUSED + FIXED (2026-07-05, in-session): latent hole in
  Linearity's AwaitResume arm (Linearity.fs ~5670-5700) — the awaited operand is consumed
  once by LLetAwait and once more via the resume closure's captureVals (it is free in
  awaitBody by construction), while countUses sees one syntactic use. Exposed by descriptor
  shapes where the operand is a tracked global-read temp (pruned JsIR drops declarations);
  proven NOT caused by the fn_apply/globals/fresh-ident changes (three legacy-knob matrix all
  still failed; knobs removed after). FIX: capture slot for the operand REUSES the already-
  consumed promiseValue copy (name-preserving — first attempt via an extra-copy prepend was
  withdrawn: it shifted copy NAMES seen by later consumers, suspected of the 11→28 jsruntime
  jump since await-OSR frame matching is name-based). Diagnostics left in tree (env-gated):
  JS_LINEARITY_TRACE_CONSUME=<prefix> stack-traces consumptions; 
  JS_BASELINE_AWAIT_OSR_DUMP_CPS_ON_FAIL=<path> dumps descriptor CPS on linearize failure.
  CLI repro: scratchpad desc1.js/desc.js with the withBaselineAwaitOsrEnv env bundle
  (JsRuntimeTests.fs ~2172) via `--baseline-v4 --run`.
  ── PENDING VERIFICATION (run was stopped; compiler+js builds green, app build pending) ──
  1) timeout 540 dotnet build app/App.fsproj
  2) descriptor repro: 0 "already consumed" expected
  3) app --jsruntime-test FAIL count: if ~12 → the 28 was the withdrawn prepend, regression
     closed; if still 28 → next suspects: flip plumbing beyond the probe (front-end forcing
     and JS_BASELINE_USE_JSIR restoration both already ruled out at 28), or the generators
     port's async lowerFuncDef restructuring — the 16 new FAILs are all async-results-
     pending/undefined signatures; sim battery standalone baseline = 355/383.
  4) full --test must complete ALL sections (was aborting after section 2).
  THEN: delete JsToHL (fallback punch list is EMPTY — zero "[jsir] fallback" across app
  suite + browse) + its inline IC seeding (HlIcSeed supersedes) + JS_FORCE_JSTOHL becomes
  meaningless. Also restore fast-path ICGet (JS_JIT_IC_CONSERVATIVE follow-up).
- [x] A1/A3 OSR contract — DONE 2026-07-14 (commit c84173bc). Contract:
  `docs/OSR-CANONICAL-CONTRACT.md`. JsIR now carries identity: `FuncDef.FuncId` +
  a siteId on `EAwait`/`EYield`/`EYieldStar`, stamped in JsAstToJsIR (the single
  construction point), deterministic + dense. `JsIRFrameState` derives ONE canonical
  `Map<SiteId, AwaitSite>`; BaselineV4 registers the OSR point with the siteId it
  already had in hand; the CPS tier looks up the same id. Frame slot order is JsIR
  declaration order. A lookup miss is a hard failure, not a silent wrong safepoint.
  DELETED (0 refs remain): tryTakeCanonicalAwaitSite + jsirFrameSafepointCursor;
  awaitResumeDescriptorCursor + awaitResumeDescriptorsByFunction;
  buildCanonicalFunctionInfoMap/NameMap + the HashIdentity.Reference dictionaries;
  exprContainsAwaitOrdinal/stmtContainsAwaitOrdinal/sliceSequencePrefixAtAwaitOrdinal
  + all ordinal threading; sortedSnapshotLocalNames/sortedSnapshotCaptureNames
  (alphabetical frame matching); emitBuildAwaitOsrSnapshot; seedJsIrFrameSafepoints.
  Net -322 lines (+627/-949) across 7 files.
  ⚠ BASELINE CORRECTION: `--jsruntime-test` is **28 FAIL**, not the 11-12 recorded
  above. Measured on HEAD independently (stash/rebuild/run) — also 28, with an
  IDENTICAL failure name set. The 11-12 figure is stale; use 28.
  Gates: js+app build 0 err; test-cps 155/155; --sim-jsruntime-test 355/383 (exact);
  browse lobste.rs renders (visually verified).
  AwaitSite.Ordinal survives as a pure diagnostic (app tests assert on the
  per-function sequence number); nothing correlates tiers with it any more.
- [ ] A4 descriptor collapse (unblocked by A1/A3): resume continuation =
  compile(JsIR, entry=SiteId). Compile.fs ~3729-4900 (~1170 lines) should shrink to a
  small function. Also removes the safepoint-shape/singleton fallbacks in the
  `descriptorInfos` filter (~Compile.fs:4700), which today paper over the CPS tier
  failing to tag its resume info with any site id at all.
- [ ] B2 call/branch kind fields
- [~] B3 LExpr elimination — INVESTIGATED 2026-07-14. The plan text above is WRONG on two counts:
  1. **"Dup/Drop as CPS annotations or emitted in LowerToLowIR" is a mis-model.** `LLetDup`/`LDrop`
     are consumed by NOTHING. LowerToLowIR *erases* them (`LDrop` → nothing, LowerToLowIR.fs:797-798;
     `LLetDup` → vreg aliasing, :785-796). They do NOT feed GC root bitmaps — stack maps are built in
     LowCodeGen from per-vreg classification (`classifyPrimResultStatic`, :1700-1717) + liveness
     (`buildGcStackMap`, :1320-1366). There is nothing to relocate: the correct move is to DELETE them.
     The "linearity" that names the file is vestigial — erased at lowering, invisible to the GC,
     required by no downstream analysis. Its only value is an incidental use-count consistency check.
  2. **The line accounting is mis-attributed.** The file is 6,255 lines and its real body is ~2,140
     lines of **await-resume/OSR machinery** (production; rebuilt by A4/A5). The "third optimizer" is
     ~2,580 lines, of which ~1,420 are **default-OFF research passes** that the FCS tracker itself
     records as neutral-or-negative (`optimizeLinearCompactFieldForwarding` — a documented LOSS;
     `optimizeLinearPredicateBranches`; `optimizeLinearLoopInvariantHoists`; `inlineLinearFunctions`).
     Only `optimizeLinearFSharpAggregates` (~690, default-ON, F# aggregate SROA) is load-bearing.
  PLAN: shrink in place (steps 1-3): delete the flag-dead passes; A/B then retire the L-level cont
  shrink (CpsOptimize already runs the same passes default-ON *before* linearize); delete dup/drop.
  ~2,200-2,600 lines, near-zero risk, and the "third optimizer" disappears as a concept — which is
  B3's actual stated goal (two optimizers: CpsOptimize + LowIROptimize).
  VETOED FOR NOW: full LExpr elimination. The load-bearing await machinery is the most origin-sensitive
  code in the backend and was rewritten TODAY (A4/A5); porting it to CpsExpr immediately risks the
  documented delayed-heap-corruption class. Also it can't be a pure rename — the microtask rewrites
  match let-style call shapes that don't exist in terminal-call CPS. Revisit after B2, once the
  await-OSR contract has been stable for a while.
- [ ] B4 typed Builtin
- [ ] B5 LowCodeGen convergence
- [x] A6 tier-up — RESOLVED 2026-07-14 as **do not build**; dead vocabulary deleted instead.
  Deleted (each proven dead): `HotLoopPoint` (one occurrence in the whole repo — its own
  definition), `YieldPoint` (also never constructed; generators register no OSR points),
  the entire `OsrPointKind` type + `OsrPointInfo.Kind` + the `kind` param of
  `registerOsrPoint` (one caller, always `AwaitPoint`; never branched on — a one-valued
  field pretending to be a choice), and `compileProgramWithTierUpRegistration` (sole caller
  passed `None None`). Await suspension is the only OSR point that exists.
  VERDICT against building real tier-up, on evidence:
  - Both tiers call the SAME runtime builtins (`obj_get_by_name`, `ic_slow_get`), and the
    repo's measured bottleneck IS that shared runtime (see the `inline-mic-no-win`,
    `js-perf-bottlenecks-deltablue`, `dynmap-perf-rework` memories). Tiering a function to
    CPS does not make those builtins one cycle faster — it only improves the code around
    them. This is structurally the same bet as the inline MIC, which was correctness-clean
    and produced a ZERO YouTube win.
  - Tier-up puts CPS compile time on the LATENCY critical path, which is the opposite of the
    goal (time-to-playback). `player_ias` already costs ~2.5s to compile in baseline alone.
  - The design excludes loop-OSR, but YT's wall is an already-executing tight loop — a
    function-ENTRY counter cannot reach it.
  - Cost: there is no per-function CPS compile entry point (CPS is whole-`HL.Module` only;
    closure conversion assigns FuncTable indices for all functions at once). The calling
    convention IS compatible (both leave thisArg at [RBP+16], argCount at [RBP+24], so a raw
    slot swap needs no adapter) — but the isolated-function compile path does not exist.
  Caveat recorded honestly: the decisive full-CPS-vs-baseline ceiling A/B on YouTube could
  not be run (`--browse` on YT hangs at `player_ias`, a known pre-existing wall). The verdict
  rests on the mechanistic shared-runtime argument plus the repo's recorded measurements.
