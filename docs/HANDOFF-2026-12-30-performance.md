# Browser performance handoff — 2026-12-30

## Start here

The last two batches (32 experiments, then 40) are **finished and pushed**. The next batch below is **proposed, not implemented**. The user is moving to another coding harness. Continue on the current canonical masters, not an old browser-local copy of the engine or a feature branch. This is an engineering handoff, not a request to rerun the previous 72 experiments.

**Recommendation:** first separate document-worker startup from actual layout. In parallel profile the FCS-generated code running the rendering engine, and the object-heavy JS tier. Keep HTML/CSS/layout and renderer work alive, but route it by those profiles. We got real wins in specific loops, text and image workloads. We did **not** get a broad first-frame win. Don't claim one.

First concrete deliverable: a trace of a fresh minimal document, Lobsters, React, GitHub and Guardian decomposing `Session.StartAsync` and first frame, plus a matched-symbol first-width CPU profile of at least one heavy page. Then select the first patch. Don't begin by building a worker pool or another global style cache.

### Repositories and known-good points

On this machine the browser checkout is `/home/dizzy/Dev/browser`; the other three are **sibling Git repositories**, not subdirectories of browser. These are publication points from the previous session, not an assertion that nobody has advanced master since. Resolve the full revisions locally. Keep other people's work intact.

| Checkout | Before structural wave | Published after wave | Ownership |
|---|---|---|---|
| `browser` | `d3cca3546` | `67377959ad` | Shell, VM document host, snapshots, workers, replay and paired harness |
| `../rbt-compiler` | `6e39363` | `fabd1866be` | JS runtime, baseline, JS optimizing tier, FCS/IR/backend |
| `../rbt-html-engine` | `019a200633` | `505bc58b1c` | HTML, CSS, style, incremental layout, text |
| `../rbt-renderer` | `3f0c83f15b` | `aff59c37dc` | Software rasterization, pixel compositing and ImageBench |

The native shared compiler work was already incorporated **in rbt-compiler** before these waves. No need to fast-forward browser to a compiler branch. Preserve the native worker and the shared CPS direction. Browser's package version numbers do not identify the sibling commits used in an experiment. Check local project references and build settings; `app/App.fsproj` needs `RbtCompilerDir` for `PublishRjsWorker=true`. Check the resolved HTML and renderer references too. Never compare a locally changed source tree against a binary still using a package instead.

Read this checkout's `CLAUDE.md`, [architecture boundary](ARCHITECTURE-BOUNDARY.md), [status and evidence index](STATUS.md), and the rules in each sibling before changes. The status document includes older runs and paths from other machines. Do not assume their recordings still exist or that the old test counts describe today's build.

## How we work

1. **User preferences.** The standing workflow was all implementation via `claude -p --model claude-opus-5-6`, including generated probes. The coordinating harness scopes, reviews, runs and rejects changes, integrates the accepted ones, commits and pushes. Keep this unless the user changes it. Don't silently substitute another model or bypass a quota. The user wants an actual technical report: what changed, mechanisms, measurements, negatives, unresolved issues, next work. A list of commit IDs is not enough.
2. **Bound the machine.** Every dotnet build, FSI probe, test, benchmark, gate or sweep runs **in the background under browser's `tools/heavy.sh -m GiB -t seconds`**, even from another repo/worktree. Use it for Claude subprocesses too. Four machine-wide admissions maximum; the governor also waits for memory and forbids swap. Never override it, kill another job, or run four unbounded compilers. Usually 2 GiB for Claude, 3–4 for small builds/probes, 5–6 for integrated Release. Use `-m:1` for MSBuild. Queue time is not execution time. Redirect logs per experiment; collect exit status, not just the last few lines.
3. **Freeze a control before editing.** Record all four revisions, local modifications, configuration, SDK, CPU affinity, snapshot identities and worker paths. Copy the complete known-good Release directory, not just `App` or a DLL. No hard links into an active build. Keep immutable source copies and separate candidate trees; exclude `.git`, `bin`, `obj` and caches. Record which compiler, engine, renderer and host each leg uses. Do not treat a different runtime, release mode or snapshot rebuild as a speedup.
4. **Parallel design, serial measurement.** Four independent coding streams with explicit files and contracts; measurement is cross-cutting, not a fifth unconstrained build slot. HTML/style and layout share a repository but have different files. Give shared compiler/host files a single integration owner. Ask Opus to edit narrow paths only, no git, shell, builds, tests or unrelated cleanup; run the checks yourself. Review diffs against the immutable control. Check canonical sources haven't moved before transferring accepted hunks. Discard scratch-only instrumentation and rejected trials, not user work.
5. **Require evidence for retention.** Define the workload, observable output, counter expected to move and invalidators before coding. A targeted negative result counts as an experiment, not a feature. Prefer deletion over a new cache, especially in the VM. Compare warmed repeated samples, both orders, and latency **and** bytes. Attribute using instrumented runs but score without tracing. Rerun surprising deltas with controlled CPU affinity, default production settings first; tiering-off runs are diagnostics only. Don't sum overlapping buckets or add independently measured medians. Record raw data and sample counts.
6. **Integrate and publish.** Test the combination, not just isolated builds. Keep unrelated failures visible with a control reproducer. Commit coherent retained changes in the repo that owns them, on master, then push to `origin master` as previously authorized. Check author and committer are `fn <fn@rbt-os.org>` in each repo. No rewriting published history, no force push, no staging unrelated files. The prior checkout had unrelated Python bytecode caches. In omp use its selective `commit` API; in another harness use its equivalent selective workflow. Don't commit publisher responses, private captures, build trees, temporary harnesses or profiling dumps.

### Hard architectural constraints

- JS names are opaque to the compiler. No property/global/method spelling tests to select code. Use runtime behavior, generic IR, representation proofs and actual feedback. A guarded fast path must preserve a complete slow path, evaluation order, effects, exceptions, `NaN`, `-0`, overflow and moving-GC behavior.
- The rendering engine runs **inside the VM via the FCS typed frontend**. The managed engine is a correctness oracle, not an alternate production page engine. Keep JS semantics and rendering logic inside the VM. No new managed callbacks to make an apparently fast path. Bulk byte work, platform services and presentation are separate.
- Baseline JS execution, hot JS compilation via CPS, and FCS compilation of F# to the shared backend are distinct. A JS-pack pass doesn't optimize FCS code. A .NET microbenchmark doesn't measure the FCS-generated machine code. Keep pack-specific code in `compiler/JavaScript`, `compiler/FSharp`, `js/FSharpRuntime`, etc.; keep shared `compiler/IR` and `compiler/CodeGen` language-neutral. Respect the repo's language-name gate.
- Preserve register kinds, live-through roots, write barriers, safe rederivation of raw heap addresses after a collection, and caller register preservation at the managed/JIT boundary. The JIT uses its own internal calling conventions. Never keep an unrooted JS reference or raw heap pointer across an allocating call. Check both verified and production collection paths when relevant.
- A valid snapshot is part of the experiment. Build the runtime and typed engine snapshots against the exact assemblies used. Never let the first snapshot-producing launch run under GC stress. Reject cold recompilation warnings, stale snapshots, or an unintended fallback. Ensure the actual tier was entered, not just enabled.

## What landed and what we learned

### Earlier wave: 32 candidates

- **Compiler/runtime** (`82b19f9`, `0477b550cb`, `6e39363`): shared native loose-equality probes for branches and materialized results, Smi paths, guarded operand reuse, independent traced/raw spill coloring and less intermediate allocation in root emission. Across 29 functions, reserved slots 369 → 340 and aligned frame bytes 3,056 → 2,832. Equality code 12,806 → 12,381 bytes. Extra move elimination and another forward Smi join pass didn't move bytes. Loose equality now resolves forwarded object identity and shares numeric conversion. Ordinary decimals take a fast path; difficult binary64 conversions use an exact VM fallback. Both tiers matched Node on 21,918 equality checks and a separate bit-level decimal probe. Do not reintroduce a second integer-only equality parser.
- **HTML/CSS** (`284094b2a8` through `019a200633` in the HTML repo): numeric entities, tokenizer reuse, ancestor and compound matching, declaration handling, inheritance and style conversion. One accidentally generic comparison boxed integers throughout cascade winner selection: roughly 2,500 → 137–158 µs and 1,216,728 → 264 allocated bytes on that isolated managed workload. Look for patterns like this, but verify the emitted VM code separately.
- **Layout**: single-pass float exclusions (9.01 → 1.44 ms), ordered flex and stacking fast paths, grid sizing, text segmentation (2.31 → 0.43 ms), repeated words, sibling inherited-style reuse, intrinsic table work. Sorted stacking 4.12 → 0.41 ms. Avoid redoing these optimizations.
- **Renderer** (`49e3cc005e`, `3f0c83f15b`): mixed-alpha gradient rows, active AA edges, streamed clip masks, component scratch and sparse bounds, image coordinates, glyph coverage and SVG flattening. Mixed gradient 3,464 → 497 µs, sparse components 3,560 → 738 µs. Pixel parity, not reduced quality.

### Structural wave: 40 experiments, not 40 shipped features

**A — compiler** (`767f5fa467`, `fabd1866be`). See `compiler/CodeGen/LowCodeGen.fs`, `compiler/JavaScript/JsLowIRPasses.fs`, `test-cps/LowIROptimizeTests.fs` in rbt-compiler.

- A1 added generated-code attribution. Across 15 sampled tier functions: 720 static branches, 737 shared calls, 1,145 spill loads, 751 stores, 373 root maps and 1,257 slots. These include cold paths, not dynamic execution counts. All 22 apparent allocation checks were return-pointer syncs. A8 found no `LetJsNewArray`/`LetHeapRecord` candidates there; don't launch general escape analysis off those counts.
- A2/A3 non-nullish fact forwarding through joins removed **zero** branches and bytes across four workloads (722 branches, 51,410 bytes either way). A6/A7 field/call/off trials put DeltaBlue at 14/17/18 ms; retained existing field policy, did not ship a new feedback-driven inliner.
- A5/A9 shared loop continuations and invariant fast-mode handling reduced the compute loop 2,732 → 2,574 bytes and spill operations 140 → 107. A4 then added a guarded raw integer prefix: prove exact integer bounds through 2^53, allow modulo-32 intermediates observed through masks, prove every exiting value fits a Smi and cannot be negative zero, share the tail with the original fallback. Final 2,987 bytes, deliberately larger. This isn't general unboxing. A10 dropped dead IC receivers from caller maps when already protected by the miss path: 1,257 → 1,214 slots, 373 → 369 maps.
- Final old/new native workers, five warmed samples each, median ms: compute **7 → 5**, Richards **10 → 10**, DeltaBlue **15 → 14**, framework updates **17 → 17**. All four results matched Node. No blanket JS throughput gain. **Trap:** a shell-exported `RBT_RJS_WORKER_PATH` initially caused both legs to compile through the new worker. Those timings were discarded; `benchcorr40.log` and `rawcorr40.log` are corrected. Unset the override, or bind it separately per leg. Use emitted code sizes and tier entries as a sanity check.

**B — styles** (`7b952b37e9`, `Cascade.fs`, `CssParser.fs`). B1 found 149/149 warm input hits and no conversions/misses in the repeated-style audit. B2 bounded full HTML start-tag hashing saved ~6% allocation but slowed Wikipedia parsing in both orders (35.2 → 40.5 and 35.6 → 37.2 ms); rejected. B3 fused normalization and removed array/list round trips. B4/B5 reused the indexed subject and stopped redundant local descendant backtracking after the left chain exhausted all possible ancestors. A deliberately deep wrong-order miss fell 1,563 → 23.6 µs. Don't generalize the shortcut to sibling-, state- or pseudo-dependent selectors. B6/B7 reduced repeated map counts and inherited-layer enumeration (36,699 → 16,043 B). B8 singleton custom-property substitution cut a 24-link case 18.4 → 8 µs. B9 direct conversion lost to the pooled dictionary; rejected. B10 reduced index construction allocations slightly. Earlier fingerprint keys sometimes cost more than the work saved; see the status evidence before trying another one.

**C — layout** (`505bc58b1c`, `IncrementalLayout.fs`, `TextLayout.fs`). C6 reuses measured word advances when text/style/order permit it. C7 retains two exact-width line layouts using spare capacity of the existing four-entry preparation bucket. It accounts for typography, fonts/generation, alignment, wrapping and hyphenation; custom measurement and bidi need care. Alternating-width text 4.396 → 0.077 ms, 6,344 → 6.6 KiB; unique-width allocations 3,193 → 2,999 KiB. These are isolated repeated-width cases. C1 sibling summaries helped one case but the accompanying C8 separate scrollbar caches regressed. C2 paint-only bookkeeping, C3 intrinsic lookup, C4 flex growth reuse, C5 grid contribution caches all cost more time than they saved. Next measure visits and invalidation causes, not more dictionaries.

**D — software renderer** (`aff59c37dc`, `Raster.fs`, `imagebench/Program.fs`). D1/D2 direct full-width AA target slices and bounded clip backdrop copies with conservative fallbacks. D3/D4/D8 retained validated sampled rows and horizontal interpolation reuse. Compare exact source rows and sample coordinates, handle aliasing, store at most 12 MiB of pixel data per thread. Not whole-page retention. Downscaled scrolling image 19.01 → 1.92 ms, cold 19.49 → 19.26 ms. D5 negative caching for empty glyphs removed 29,568 B/frame in an integer-position workload; fractional caching rejected. D6 vectorized disjoint spans. Initial overlapping self-blit regressed ~435 → 625 µs, so split out a forward scalar path; final paired control ~410 vs ~300 µs, opaque ~366 → 45 µs. D7 reusable blur scratch halved filtered-blur allocations. Backdrop timing noisy; don't claim a reliable latency gain. Whole-frame scrolling reuse was not safe given mutable images, changing scroll layers and platform-owned buffers.

**E — measurement** (`67377959ad`, `tools/page-pair.sh`, `tools/page-pair.fsx`). We now have a reusable offline ABBA comparison. Control generates dashboard, table and SVG. Supply five additional frozen HTML cases for the full eight. Fresh documents, isolated home/cache, network namespace, 1024×720 scale 1, CPU rendering. Compare first raw BGRA bytes plus SHA-256 and actual offsets across 32 states (open/scroll and synthetic mutations). Check each mutation against a freshly constructed equivalent document. Round 0 is a correctness reference and warmup; it is not scored. Pixel mismatch withholds the summary. This is **not** hydration, navigation, actual network time, GPU presentation, or a full-page visual comparison. Extra HTML is script-free, with Styles embedded where possible; non-inlined resources can be absent. Interactive recordings exercise a separate path.

## Evidence and calibration

**Private local data**, retained outside git: `/var/tmp/rbt-offline.5Z7y/` (~55 MiB at handoff). `/var/tmp` can be cleaned; preserve a private copy if needed. Do not publish the recordings. The previous `struct40.*` and `batch32.*` scratch worktrees and control binaries were removed. No dependency on previous harness shell variables or Python kernel state.

- `pages/{github,guardian,lobsters,react,wiki}/page.html`: the five static extras. `recordings/<site>/seed/` and `seed.tsv`: response bodies and manifest, used with `tools/site-replay-gate.py` for react/github/guardian. Don't mutate those seeds. Replay uses private copies. `tools/site-compat.py` and `tools/site-replay-gate.py` describe capture/freeze options if absent; a new recording is a **new baseline**. Validate lazy resources as well as initial scripts.
- `evidence/summary.tsv`, `logs/{base1,new1,new2,base2}.tsv`, `base1/`, viewport PNG previews, `baseVM.log`, `vm40.log`, `baseframes.log`. `reversed-synthetic.tsv` **swaps the sides**: new binary is the base column there. `focus1..4.log` are pinned with .NET tiering off; `focused1..4.log` pinned with default tiering, old/new/new/old. `interactive.txt` is a filtered excerpt, not the complete replay log.
- `evidence/{control,net10.0}.*.trace` = old/new JS worker traces. `benchcorr40.log`, `rawcorr40.log`, `finalA40.log`, `finalB40.log`, `bbase40.log`, `finalD40.log`, `aliasD40.log` and per-track log directories. Temporary JS/FSI microbench scripts were not all retained. Don't promise exact reproduction of unpublished scripts; use checked-in tests and recreate only the small probes necessary for the next decision.

Four measured samples per build/page (two per leg), medians in milliseconds. Last three columns are candidate phase medians from raw logs, **not additive**. `open.start` is the measured document start call including worker and document work, not a pure process-start measurement. `style-layout` is a combined worker bucket; paint is display-list production, not raster.

| Static case | Control open | Candidate open | Change | Start | Style/layout | Paint |
|---|---:|---:|---:|---:|---:|---:|
| Lobsters | 1547 | 1507 | −2.6% | 1281 | 82 | 16 |
| Wikipedia HTML | 3592 | 3513 | −2.2% | 1477 | 1819 | 44 |
| React Learn | 2278 | 2256 | −1.0% | 1305 | 869 | 13 |
| Guardian | 4737 | 4851 | +2.4% | 1686 | 3033 | 29 |
| GitHub Linux | 5120 | 5291 | +3.3% | 1929 | 3197 | 20 |
| Dashboard | 1480 | 1540 | +4.1% | 1336 | 141 | 11 |
| Table | 1613 | 1609 | −0.2% | 1297 | 164 | 20 |
| SVG | 1390 | 1372 | −1.3% | 1279 | 24 | 2 |

**Interpretation:** broad first-render performance remained near flat. Small sample, shared machine, different pages and real jitter. Dashboard text mutations initially appeared 31–33% slower; reversal was mixed. On one pinned CPU, production tiering, eight measured samples/side, mutations 1–4 were 26.2 → 24.7, 25.8 → 26.6, 25.9 → 27.0, 26.7 → 24.7 ms. No stable large regression; do not claim a gain either. Earlier React first-width samples showed 54–56% in style/cascade, **historical**, different recording and builds. Reprofile. One diagnostic React replay showed three minor collections, ~65 MiB promoted, 152 ms total pause mostly copying; another saw 243 ms. Trace overhead and changing load matter. Don't project these onto other pages.

### Correctness state at handoff

- Combined Release build including AOT compiler worker and typed engine: 100 warnings, 0 errors. JS runtime 593/593, installer/fetch, LowIR optimizer, codegen and four tier stack cases passed. GC poisoning/verification passed. Native arithmetic edge probe 475/475 identical to control under normal and stressed execution, **not** 475/475 versus Node. Renderer SIMD and scalar ImageBench and 28 workload hashes matched. Eight VM/.NET display-list cases had no differing ops and matched old outputs. Scroll/jitter/canvas/attribute/text/class/append checks passed. All paired frames matched; first views visually inspected.
- **GitHub solved by better capture, not engine edits.** Old 68-response seed omitted four JS dependencies of `react-partial[partial-name="marketing-header"]`: chunks 42155, 4926, 54680 and 7207 (marketing header), pinned to the original webpack runtime. With those responses both builds opened and closed Products. The retained seed is the extended one. Don't weaken the probe or manually toggle UI state.
- **Guardian remains red in strict offline replay.** Page renders, menu opens and closes, `probe=done`, then an uncaught offline miss for `ophan.theguardian.com/img/1` fails the gate on both builds. Don't send analytics, fabricate a response, ignore promise errors or call this a clean pass. Keep interaction outcome and resource completeness separate. React theme round trip and GitHub menu passed.
- **Two pre-existing JS bugs.** `>`/`>=` value and branch forms run observable `ToPrimitive` right-to-left for object operands on both tiers. `jsLessThan`/`jsLessOrEqual` receive swapped arguments; reversing comparison direction must not reverse conversion order. See `js/Compile/BaselineV4.fs`, `compiler/CodeGen/LowCodeGen.fs`, `js/Runtime/Builtins.fs`. If both `valueOf` calls throw, the wrong exception wins. Other 24 tested forms agreed with Node. Separately, three cold/hot/short `wrapping-past-exact` cases differed from Node before and after A4. Reduced lead: `x=0`, `y=-9007199254740995`, `(y*8388593+x*5)&134217727` yielded 0 vs Node 100663296. Isolate parsing, double arithmetic and ToInt32 independently. Fix correctness separately, without specializing on the repro or changing benchmark expectations.
- **Standalone HTML tests stop early** in `../rbt-html-engine/tests/Program.fs` at 100A near line 2453. Expected four child-array allocations, observed zero, tagMaps=1, both relayout counts zero. Identical on untouched control. Do not report later assertions as passed or casually change the expected count. Investigate the obsolete counter contract separately. The focused fresh/incremental layout and style differential tests were green.

## Reproduction runbook

Examples assume Bash from `browser`, a machine with the project SDK, local references, Linux `bwrap`, Python 3 and existing restores. Run **one section at a time**, with the controller collecting each job via its background wait mechanism. `wait` below is the shell equivalent. No bare foreground dotnet. Don't paste a whole sweep into a limited machine.

```bash
ROOT=$PWD
CC=$(realpath ../rbt-compiler)
HTML=$(realpath ../rbt-html-engine)
RASTER=$(realpath ../rbt-renderer)
APP=$ROOT/app/bin/Release/net10.0
DATA=/var/tmp/rbt-offline.5Z7y
RUN=$(mktemp -d /var/tmp/browser-perf.XXXXXX)
chmod 700 "$RUN"
unset RBT_RJS_WORKER_PATH
# Only if APP is the verified pre-change build; otherwise build the control first.
cp -a "$APP" "$RUN/control"
```

```bash
# Rebuild after integrating source changes. Make sure local project references are live.
tools/heavy.sh -m 6 -t 2200 dotnet build app/App.fsproj -c Release -m:1 \
  --no-restore -p:NuGetAudit=false -p:RbtCompilerDir="$CC" -p:PublishRjsWorker=true \
  >"$RUN/build.log" 2>&1 & job=$!
wait "$job"
```

On a fresh clone restore the actual projects required by the current manifests first, also through the governor. Never time a snapshot-building launch against a warmed control. `JS_SNAPSHOT_REQUIRED=1` helps catch setup errors. For a deep attribution run keep the perf map from the **exact same engine image**. Rebuilding an image to generate symbols changes the artifact under test; do that on a separate profiling copy.

```bash
# OUT must not exist. Use "" instead of "$DATA/pages" for synthetic-only runs.
tools/heavy.sh -m 4 -t 1500 env JS_SNAPSHOT_REQUIRED=1 \
  bash tools/page-pair.sh "$RUN/control" "$APP" "$RUN/pair" "$DATA/pages" 2 \
  >"$RUN/pair.log" 2>&1 & job=$!
wait "$job"
```

```bash
# Compare new VM to .NET. Also run on control to its own --out and diff -qr both dirs.
tools/heavy.sh -m 4 -t 420 env JS_SNAPSHOT_REQUIRED=1 BROWSER_HTTP_CACHE_MODE=offline \
  bwrap --die-with-parent --unshare-net --bind / / --dev /dev -- \
  "$APP/App" --engine-diff-batch "$RUN/pair/cases" --out "$RUN/vm-new" \
  >"$RUN/vm-new.log" 2>&1 & job=$!
wait "$job"
```

```bash
# Score without traces. Run Guardian separately to preserve its known failure.
tools/heavy.sh -m 4 -t 300 env PROBE_APP="$APP" PYTHONDONTWRITEBYTECODE=1 \
  python3 tools/site-replay-gate.py --root "$DATA/recordings" run react github \
  >"$RUN/interactive.log" 2>&1 & job=$!
wait "$job"
```

```bash
# Diagnostic example, not a latency score. Use unique paths for each build/site.
tools/heavy.sh -m 4 -t 200 env PROBE_APP="$APP" REACT_REPLAY_TRACE=1 \
  ENGINE_START_LOG="$RUN/react.start" JS_GC_PAUSE_LOG="$RUN/react.gc" \
  JS_BUILTIN_COUNTERS=1 JS_BASELINE_V4_PROFILE=1 WASM_PAGE_TRACE=3 \
  PYTHONDONTWRITEBYTECODE=1 python3 tools/site-replay-gate.py \
  --root "$DATA/recordings" run react >"$RUN/react.profile" 2>&1 & job=$!
wait "$job"
```

`WASM_PAGE_TRACE=3` forwards worker stderr, including page compiler timing which otherwise stays in a bounded tail. Logs can be sensitive. `ENGINE_START_LOG` marks include process, PID, comparable Stopwatch ticks, cumulative CLR JIT methods and milliseconds. `REACT_REPLAY_TRACE=1` prints BUCKET/MARK/QUEUE. `detail.*` is nested. Check both JS baseline profile line types, especially `compile-baseline-v4-page-source-profile`. Avoid treating `worker.vm.turn.drive` as pure JS. See `app/src/{EngineAttribution,EngineProfiling,EngineProcessSupervisor,EngineDocumentSession,EngineDocumentWorker}.fs`.

Other scoped commands to put **behind `tools/heavy.sh ...` in the background**:

- `env PROBE_APP="$APP" bash tools/frame-bench.sh all 24` (24 samples after warmup; use narrower modes during investigation).
- `env JS_SNAPSHOT_REQUIRED=1 "$APP/App" --jsruntime-test`; `env JS_HOT_CALL=7 JS_HOT_BACKEDGE=12 JS_HOT_TIER_SYNC=1 "$APP/App" --rjs-installer-test`; `node tools/js-tier-fetch-gate.mjs "$APP/App.dll"`.
- In rbt-compiler: `dotnet build test-cps/Test.fsproj -c Release -m:1`; `dotnet test-cps/bin/Release/net10.0/Test.dll --lowir-optimize-test` and `--low-codegen-test`; `--compiler-stack-case CASE 16` for `js-tier-equality`, `js-tier-enter-backedge`, `js-tier-receiver`, `js-tier-nonlocal-gc-stress`. Exercise publishing changes with `JS_GC_VERIFY=1 JS_GC_STRESS=16384 JS_GC_POISON=1` after a clean snapshot. See project rules for stricter stress and traps.
- `JS_HOT_TIER=1 JS_HOT_TIER_SYNC=1 JS_HOT_CALL=100 JS_HOT_BACKEDGE=500 JS_TIER_INLINE=fields JS_TIER_TRACE=1 JS_CODEGEN_PHASE_TRACE=1` are useful **diagnostics** with `"$APP/App" --baseline-run FILE.js --rjs-worker`. Compare Node answers, baseline, call-tier and backedge/OSR; verify `tier-enter` and compilation logs. Look at `scripts/bench_tier_sustained.py` for workload construction. Score without instrumentation, identical policy both legs.
- In rbt-renderer: `dotnet build imagebench/ImageBench.fsproj -c Release -m:1`, then `dotnet imagebench/bin/Release/net10.0/ImageBench.dll` both default and `DOTNET_EnableHWIntrinsic=0`. Include overlapping buffers, transparent pixels with nonzero RGB, clipped extremes, mutated image rows, backdrop and SIMD tails.
- In rbt-html-engine: `dotnet run --project tests/Rbt.Html.Engine.Tests.fsproj -c Release` has the 100A caveat. Require a targeted fresh-vs-incremental differential; the typed VM combined build and VM/.NET gate are mandatory, even for an obvious F# optimization.
- For **visual fixes** follow the headed workflow in `CLAUDE.md`: run headed, capture via `tools/browser-ctl.fsx`, actually inspect the PNG, leave the instance running per project convention. Paired static pixels alone aren't proof of a headed fix.

## Proposed next batch — startup and FCS/CPS first

These are candidate experiments, not promises or permission to land complexity. Prioritize by **recoverable milliseconds × frequency**, not number of patches. A measured rejection is fine. Use the first evidence to drop low-value branches. Keep correctness work in separate commits and benchmark it independently.

### Track S — document startup (highest priority, browser host)

**Question:** how much of the ~1.3 s apparent floor belongs to spawning, CLR JIT, mapping, VM entry, service initialization, parsing or actual work? An empty document is required to answer this. The 300 ms aspiration is for the avoidable startup component, not a promise to load GitHub in 300 ms.

| ID | Experiment | Decision and gates |
|---|---|---|
| S1 | Minimal, blank-with-text, Lobsters, React and GitHub; trace process creation → IPC ready → worker init → snapshot restore → first VM call → start response → first usable frame. | Account for wall, process CPU, JIT deltas, page faults, RSS and native round trips. Confirm what `StartAsync` actually contains. Measure fresh worker in warm parent separately from fresh parent. |
| S2 | Compare cold first document vs later isolated documents, same binary and input. | Separate OS page-cache benefit from reusable process initialization. No system-wide cache drops or shared mutable world. |
| S3 | Inspect `worker.vm.thread-start`, `worker.jit-call-other`, thunk init and per-request thread marks. | Establish whether these are true thread launch costs or time charged between broad marks. Split gaps before optimizing. |
| S4 | Count managed methods JITted before first frame. Compare standard Release with a private targeted precompilation experiment if justified. | Include binary size, mapping and subsequent latency. Don't hide work with an earlier timestamp or permanently disable tiering. |
| S5 | Attribute heap/snapshot pages mapped, copied, dirtied, zeroed, relocated and registered. | Remove proven duplicate work; preserve snapshot keys, independent writable state, invalidation and failure reporting. |
| S6 | Inventory native service tables, font catalog, bridge installers and repeated bootstrap queries. | Prepare invariant data once or batch queries only where measured. No cross-origin state leakage or new managed semantic path. |
| S7 | Prototype **one prewarmed unused worker** if launch still dominates. Compare against lazy cold launch. | Separate queue wait, fill cost, idle RSS and time-to-first-use. No pre-executed page, no recycling a dirty world. Test cancellation, failed nav, shutdown, crash, process supervision and resource caps. |
| S8 | If warranted, evaluate clean snapshot cloning/reuse under repeated navigation. | Fresh realm, storage partition, cookies, credentials, pending tasks, listeners, timers, cache ownership, handles, worker faults and stale IPC must be isolated. Reject speculative pools without lifecycle proof. |

**Stop rule:** if the dominant interval is script/layout already inside `StartAsync`, route it to F/J/L; don't disguise it as startup savings. If a prewarm hides cost but harms first launch, report both.

### Track F — FCS-generated rendering code through CPS (co-highest priority)

Start with `docs/evidence/react-svg-admission/react-first-width-profile.txt`, `tools/gcsample/{gcsample.c,report.py,engine-symbols.sh}` and the current engine build targets. Some old scripts reference Debug or a historical compiler path. Read before use. `JS_PERFMAP=1`, `JS_PERFMAP_INTERVAL_MS`, `GCSAMPLE_PID=1`, `GCSAMPLE_WINDOW`, and `BROWSER_VM_LAYOUT_TRACE` are starting points where supported. Match map and snapshot exactly. The worker's small runtime map alone cannot name the engine image. Measure initial width, scrollbar width and incremental updates separately. Inclusive stacks are not self time.

| ID | Experiment | Required proof |
|---|---|---|
| F1 | Profile actual FCS-generated first-width code on React, GitHub, Guardian; include narrow minor workloads. | Rank self/inclusive CPU, hot call sites, allocation bytes and GC pauses. Identify unresolved symbols. Baseline emitted size and root traffic for hot functions. |
| F2 | Follow one hot collection pipeline from F# through typed lowering, CPS, SSA/LowIR to machine code. | Identify concrete redundant work: repeated lookup, list materialization, tuple construction, iterator state or generic dispatch. Choose the earliest correct layer to remove it. |
| F3 | Compare structural equality and comparison on known primitive representations. | Specialize only with representation/type proof; preserve ordering, NaN, null, custom equality, exception semantics and generic fallbacks. Compare VM against .NET. |
| F4 | Inspect map, set and list traversal in cascade and layout. | Count traversals, closure calls, boxes and per-entry allocation. Try fused enumeration or elimination of dead intermediate state before inventing a cache. |
| F5 | Non-escaping closures, known local calls and dead environment loads. | Quantify reachability and actual allocation sites first. Preserve captured mutation, recursion, exceptions, currying and identity. Previous SSA work already cut some loads 231 → 1. |
| F6 | Short-lived records, tuples and option/result wrappers. | Scalarize only with a non-escape proof, including aliasing and exceptional exits. Check representation matrix and roots across safepoints. |
| F7 | Numeric loops and induction variables: unboxed integer/float chains and redundant conversions. | Inspect actual FCS kinds, overflow, widths, sign extension and float behavior. Don't copy the JS Smi pass into generic code. |
| F8 | Continuation argument pruning, split live ranges, spills and redundant reloads in identified hot code. | Compare dynamic execution as well as emitted bytes. Keep correct parallel moves, backedges, exceptions and stack maps. |
| F9 | Root publication and write-barrier traffic on fresh aggregate construction. | Require a no-intervening-collection or equivalent proof. No broad barrier suppression. Verify GC stress, full collection and production path. |
| F10 | Attribute promotion volume and survival in layout. | Distinguish allocations that die young from retained graphs/caches. Optimize causes before heap tuning. Report peak memory, GC copy time, promoted bytes and mutator latency. |

Initial success criterion: reproducible reduction in first-width VM CPU and/or allocation on at least two real pages, not merely fewer managed allocations or a smaller snapshot. For shared-backend changes include both language packs' affected callers and the repository's applicable FCS representation and differential gates. Keep the mechanical refactor and code-changing optimization separate.

### Track J — JS object-heavy workloads and independent bugs

- **J1.** Build a dynamic profile of Richards, DeltaBlue, framework row reconciliation and the actual React/GitHub interactions. Record tier entry, compile time, IC own/prototype/dynamic/accessor/missing paths, shape changes, slow calls, allocations and deoptimizing exits. A static branch count alone is insufficient.
- **J2.** Identify consecutive field reads dominated by a proven receiver shape. Reuse checks only until mutation, unknown call, accessor, proxy, prototype change, GC or aliasing invalidates the proof. Exercise forwarded objects, getters with side effects, prototype changes and mixed shapes.
- **J3.** Compare site-specific profitable direct method calls and inlining using the actual feedback collection path in `js/Compile`, not just a blanket policy toggle. Preserve receiver, `this`, argument evaluation, exceptions and megamorphic fallback. Account for compile time and code growth.
- **J4.** Profile constructor initialization and short-lived objects/closures in a workload that actually allocates them. Locate opportunities before lowering destroys escape information. Reject if the backend sees only return-pointer synchronization again.
- **J5.** Look for arithmetic opportunities not covered by masked integer chains. Require measured frequency, exact numeric semantics, bounded fast-path duplication, and call-tier/OSR/GC parity. Don't broaden a guard merely to win compute.
- **J6, separate correctness change.** Repair `>`/`>=` source-order coercion in both tiers. Recreate a Node matrix for all four comparisons, both branch and materialized forms, numbers, strings, NaN, BigInt/Symbol, `valueOf`/`Symbol.toPrimitive`, throw-left/right/both, mutations and nested calls. Convert left then right; compare with appropriate orientation. Never implement `>=` as a naive negation that admits NaN.
- **J7, separate correctness change.** Reduce the large-number wrap discrepancy above. Compare literal vs decimal string, binary64 words, multiplication, addition, and bitwise conversion individually. Fix the responsible semantic layer. Use independent expected answers; old/new agreement alone isn't correctness.

### Track L — structural HTML/style/layout reduction

- **L1.** Count per-document nodes parsed, selector bucket candidates, predicates, dynamic pseudo tests, style inputs hit/miss, long-map equality, conversions, generated boxes, intrinsic measures, line breaks and flex/grid passes. Separate initial width, scrollbar retry and single-mutation cases. Sample or disable counters for scored runs.
- **L2.** On GitHub and Guardian identify which subtrees/properties account for repeated work. Compare a traversal that never had to happen with one that merely had a cheap cache hit. Optimize the larger cost. Keep HTML tokenizer work active only if it shows up on real documents; don't repeat full-tag hashing.
- **L3.** Move proven stylesheet invariants out of per-element resolution. Use existing keyed matching and scoped dependency summaries; preserve source order, specificity, pseudo-elements, interactive state, sibling/ancestor relationships, custom variables and container queries. A cache key must demonstrably cost less than the work saved.
- **L4.** Trace invalidation from DOM/style mutation to the first unnecessary layout call. Try stopping propagation at a proven boundary before building new lookup tables. Color-only changes should not cause line breaking or intrinsic sizing. Include inherited color, generated content, `currentColor`, pseudo states and font changes.
- **L5.** Quantify why the second scrollbar width pass repeats work. Reuse only width-independent results with explicit invalidators. Include percentage lengths, min/max-content, line wrapping, viewport units, scrollbars appearing/disappearing and font-generation changes. The two-width text cache already exists.
- **L6.** Compare a one-row change in a large table and one-card change in a dashboard against clean recomputation. Count visited/recomputed nodes, not just wall time. Include insert, removal, reorder, class, text, parent style, layout-affecting descendant and resize. Demand geometry, display-list and pixel equality.

### Track R — retained rendering, not another blanket raster pass

- **R1.** Instrument the path from DOM dirtiness through frame `OpsUnchanged`, translation, scroll resolution, paint bounds, raster and presentation. How often is unchanged content repainted? Are we CPU-raster-bound on sustained interactions? Keep the native renderer and host owners coordinated.
- **R2.** Define a damage contract with stable ownership/versioning, previous **and** new bounds, clip, scale, transforms, opacity, stacking changes, filters/shadows, backdrop dependencies and mutable media. Unknown means full redraw. Do not infer immutability from pointer equality.
- **R3.** Prototype a narrow retained layer or viewport region only where R1 demonstrates benefit. Validate scroll-exposed strips, sticky/fixed elements, z-order, disappearing content, animated canvas, image mutation, zoom, resize, external textures and platform buffer lifetime. Bound resident memory in bytes, not just entry count.
- **R4.** Compare every incremental output to a full redraw including scalar/SIMD, aliasing, AA tails and nonzero transparent RGB. Report p50/p95/p99 frame time, over-budget frames, bytes copied and peak retained memory. Keep a simple full redraw if consistency or memory cost dominates.

### Suggested sequence and exit criteria

1. Establish clean controls, private data, worker provenance and gates. Run S1–S3, F1–F2, J1 and L1/R1 first. No architectural implementation before the relevant attribution. Stagger admission within four slots.
2. Select the largest measured startup interval, one hot FCS pattern, one object-heavy JS path and one unnecessary style/layout traversal. Give each a falsifiable before/after prediction. Let R2 proceed as design while these run. Keep JS bug fixes independent of optimization scoring.
3. Integrate winners incrementally; use isolated builds for attribution and combined Release for acceptance. Repeat ABBA against the same frozen inputs. For noisy changes use more pairs, reversed order and pinned CPUs. Include hydration and real interaction, not only static pages. Preserve pixel, semantic, memory and lifecycle gates.
4. Aspirations, not forecasts: bring avoidable startup toward **<300 ms** from the measured ~1.3 s start-call floor; reduce first-width style/layout materially on at least two heavy pages; seek **10–20%** first-frame and object-heavy JS gains. Treat a real isolated win as such even if it misses the aggregate target. Reject reliable unrelated regressions, hidden cold-start work or excessive memory cost. Don't silently treat known failures as passes.
5. Hand back exact repo tips, retained and rejected experiments, sample counts/variance, absolute milliseconds, memory tradeoffs, remaining bugs, evidence paths and the next decision. The useful result is knowing which work disappeared from the real browser, not how many candidates were tried.
