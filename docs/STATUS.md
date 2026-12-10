# Work status and queue

## Investigation results and implementation queue (RAM-limited)

Saved [source evidence](evidence/react-svg-admission/): the two original React timing captures, matrix fault and wrapper control, circle-scene control, headed viewport crop, HTML witness, pixel/click check and VM/.NET draw-op comparison. Timings within a worker phase and its native queries overlap; do not sum them.

**Implementation (2026-12-03):**

| Investigation | Landed in the worktree; focused evidence |
|---|---|
| 1. Admission | Cross-slot reservations and live-scope accounting. Cold Wasm reuses an admitted cgroup or requests a standalone 4 GiB no-swap slot without queuing. Packaged nested and standalone checks passed for startup failure, deadline and killing the owner or compiler with a surviving descendant; a real one-function compile verified its digest and private-directory cleanup. |
| 2. Typed aliases | `TypedLower` uses the module slot declaration's function type when FCS reports a tuple on the intermediate application. [Before HL](evidence/react-svg-admission/determinant-before.hl) showed two unary calls to a two-parameter closure. [After](evidence/react-svg-admission/alias-after.txt): the original matrix and its three controls all return 41; determinant and wrapper both −2; effectful unary staging 1083. All seven agree with .NET. |
| 3. First-frame layout | Share root font size/line height and `:has` projection across the two scrollbar widths, within one synchronous layout only. Root `rem` changed correctly after a descendant class mutation. See the whole-build replay below; root-metric savings were not isolated. |
| 4. SVG geometry | The client index expands SVG descendants when a requested node needs its owning viewport. `svg-shape-geometry-paint.fsx`: an HTML rect read beside 100 SVGs built zero scenes, the shape observer built one, and a mutated circle had fresh bounds. |
| 5. External SVG | A delivered resource lazily replaces its markup with the parsed root and indexed sheet; layout/cascade still uses each destination. Two image widths, repaint and same-URL replacement passed (`svg-shape-geometry-paint.fsx`). |
| 6. URL queries | Production `--engine-vm-lifecycle-test location`: no query for `href`; one per distinct other component per current URL; synchronous history changes, a fresh document and a user getter passed. |
| 7. SVG correctness | `<use>` paints primitive references and referenced group transforms (51/51 VM/.NET ops). Groups and paths clip paint and clicks to the union of path children, including opposite winding, overlap and gaps. SVG presentation attributes and inline styles now parse fractional opacity like stylesheets: `.5`, `0.5`, `50%` and `+.5` give the same translucent fill, and fill opacity multiplies color alpha ([pixels and ten headed clicks](evidence/react-svg-admission/fractional-alpha.png), 90/90 ops). SVG line paint and hits share dash patterns and offsets ([six headed clicks](evidence/react-svg-admission/dash-clicks.png), 48/48 ops). Visible nested overflow, primitive gradients and image placement remain open. |

**Fixed Quick Start replay:** [raw observations and binary hashes](evidence/react-svg-admission/react-offline-abba.txt). `tools/react-replay.fsx` compares the archived `browser-tracefree` build to the newer working build, not just the last layout patch. Each fresh process got a private copy of the same 124 recorded response bodies (38 font URLs), original `https://react.dev/learn` origin, offline HTTP cache, network proxy disabled by pointing it at a closed port, identical layout viewport (1024×706) and scale (1). In A/B/B/A order after the build completed, mean time from local HTML read to first decoded Quick Start frame was **6.369 → 4.366 s**; to verified router readiness and a dark/light theme round trip, **11.989 → 5.548 s**. All four first frames had 2,894 glyph ops. Two runs per binary, not a live-navigation measurement, a presentation timestamp, or an isolated attribution to any one change.

The [first-frame accounting](evidence/react-svg-admission/react-first-frame-accounting.txt) puts style/layout at 2.01–2.10 s in two frozen traces. A separate [per-width trace](evidence/react-svg-admission/react-layout-widths.txt) measured 1.73 s for the initial 1024 px pass and 0.53 s for the 1009 px scrollbar pass. Profile the first pass before changing scheduling.

In the [matched first-width profile](evidence/react-svg-admission/react-first-width-profile.txt), cascade/style accounted for 54–56% of worker samples. A [per-element fingerprint](evidence/react-svg-admission/style-fingerprint-ab.txt) cut key comparisons but regressed shared long CSS values. [Preparing the contribution once](evidence/react-svg-admission/prepared-style-fingerprint.txt) fixed that regression and preserved the entire React display list, but won only three of six untraced first-frame pairs. Production retains the count-based key.

The [conversion profile](evidence/react-svg-admission/style-conversion-profile.txt) led to [reusing resolved shorthand and background values](evidence/react-svg-admission/style-local-reads.txt): fewer managed allocations, no consistent React latency win. [Repeated stylesheet dependency queries](evidence/react-svg-admission/cascade-outside-conversion.txt) now run at [stylesheet scope boundaries](evidence/react-svg-admission/selector-projection-scope.txt), not per node. Median frozen React first frame 5166 → 4651 ms in six paired replays, with identical draw ops. [Indexed selector profile](evidence/react-svg-admission/indexed-selector-profile.txt): predicate checks dominate bucket gathering. [Skipping pseudo-only candidates](evidence/react-svg-admission/pseudo-only-admission.txt) removed 14,427 failed checks but won only two of six frame pairs; not merged. Next: attribute CPU inside the predicate by operation, not by reject count.

The [matcher profile](evidence/react-svg-admission/matcher-entry-profile.txt) and [capture trace](evidence/react-svg-admission/matcher-capture-provenance.txt) led to [dead closure-load pruning in SSA](evidence/react-svg-admission/ssa-env-load-pruning.txt): matcher entry loads 231 → 1. The [native size audit](evidence/react-svg-admission/compiler-code-size-audit.txt) found 381,262 copies of a 73-byte GC barrier. [Nursery closure initialization and shared store barriers](evidence/react-svg-admission/shared-store-barriers.txt) cut native code 83.25 → 50.02 MB with identical React draw output. The mutation microbenchmark was 3.2% slower on pinned medians; no page-speed claim.

One renderer dispatch now serves both document commands and the differential oracle. Per-function closure layouts, shared direct-inline return joins, compact edge moves and shorter field encodings bring the rebuilt native segment to **23,132,392 bytes** (previously 50,017,704). The managed oracle matched 576/576 selector fixture ops; frozen React's 13,272-op frame retained its SHA-256 and the router/theme interaction passed. These are combined code-size and correctness results, not a page latency comparison.

**Original findings and remaining leads:**

1. **Admission (wrapper fixed):** previously two 6 GiB jobs could both start at 8 GiB available before either allocated. This does not identify the cause of past swap activity. `tools/heavy.sh` now admits under one lock, charging full caps against available memory with 2 GiB headroom. It counts named scopes with surviving children, even without a launcher lease. This may queue early when a job is already resident. `gc-trap.sh` now goes through admission. Ordinary document workers inherit the launcher scope; the cold-Wasm `EngineProcessSupervisor.prepare` still creates a separate 4 GiB scope. Next investigate that launcher's cancellation and cgroup ownership before changing it.
2. **Compiler correctness:** a 15-function matrix probe faulted with the callee's native entry address in the second tuple slot. Explicit-argument wrappers returned checksum 41; the full circle scene returned 183. `TypedLower` distinguishes a module value from a function declaration; the indirect emitter saves the target before pushing arguments. Under-application fits the dump; the first faulty pass is not established. Next: preserve a two-tuple determinant regression (`alias (1.,2.) (3.,4.)` must equal −2), vary the two aliases independently and compare typed tree, HL and LowIR. Do not flatten effectful unary stages.
3. **First frame:** saved `browser-local-lines` / `browser-flex-phase` live React traces returned frame 0 at 7.139 / 7.639 s, including 3.290 / 3.539 s style/layout and 0.173 / 0.192 s paint. Interaction verified at 10.063 / 10.615 s. These are harness milestones, not screen-presentation timestamps. Wide and scrollbar-width passes occur before paint; don't add those times again. Startup had 38 font queries (0.480 / 0.619 s). Determine which faces are needed before deferring any: different advances change wrapping and synchronous rects.
4. **Geometry:** `VmDocument.indexClientBoxes` constructs every visited outer SVG's scene even for one HTML rect. Direct pointer hits are narrower. Repeated rect reads share the index; scrolling can rebuild the client index without rebuilding local scenes; every layout clears both, and disposal releases them. Next: defer indexing SVG descendants until needed. Count scene builds with 100 icons: HTML read 0, first shape 1, repeat 0 additional. A `cx` mutation must change both bounds and hits.
5. **External SVG reuse:** `ResourceStore.deliverImage` retains source text and intrinsic size. `Paint.renderSvgImage` reparses markup, stylesheet and cascade on each actual paint. Two sizes painted twice imply four parses, not four on an already cached frame. Cache DOM and indexed sheet per resource revision; keep viewport-dependent style and geometry separate. Check one parse across those paints and a new parse on same-URL replacement.
6. **JS startup:** compile logs show distinct React chunks, not expensive duplicate compilation. The stronger pre-interaction lead is 205 synchronous location queries in each trace (64 / 126 ms), **after** frame 0. `VmEntry.locationComponent` sends the URL and part; `EngineVmHost` returns the unchanged URL for `href`. Count distinct keys first. Test runtime-selected parts before/after same-stack `history.replaceState` and across documents. Cache native answers, not property lookup; user getters must still run. Measured round-trip time is an upper bound, not predicted savings.
7. **SVG follow-ups (source predictions):** paint resolves only groups/symbols for `<use>`, while hits resolve arbitrary IDs; CSS clip paths are read from computed style for paint but attributes for hits; dashed line hits honor gaps while the host solid line command drops dashes. Nested viewports clip even with visible overflow, primitive gradient fills take a solid-color path, and external SVG bypasses bitmap object-fit/background placement. First witness: a `<use>` referencing a filled path should both paint and receive the interior click. Check a pixel and an event, not just draw-op equality.

**Verified SVG baseline:** Chrome and the headed production VM agree: circle rect `(50,50,40,40)`, `(70,70)` targets the circle, `(51,51)` the viewport, inline blue overrides a red presentation attribute. VM/.NET: 20/20 witness ops identical. Four focused managed regressions passed. This is correctness evidence, not a timing claim.

## State, 2026-11-21

Handoff: GC roots are explicit in LowIR (merged); paint now reuses layout's lines (`38fd8fdaee`).
The long-session catch-frame GC fix (`eb444cea85`) and buffered frame writer (`89f8a54aa5`) are merged locally.

Merged to master (local, not pushed; each verified as a test merge in browser-verify with the full gate set - build,
lang-name, conformance, HL, --test, stress 4096 / 16384 / 16384 no-verify / 16384 full-every-4, test-cps, --browse,
engine snapshot + oracle, measure, FCS sweep, repr, small-heap - all at the baselines below):
- Precise GC roots, `typed-lowir-2` .. `typed-lowir-7` (last merge 615b561a). Every LowIR register states its kind
  (Value / Ref / Int / RawAddr / Float) where it is made, and above LowIR the binder does (`Ident.Kind`); a root is a
  Value / Ref register live at a safepoint. The usage inference (computeKnownRefVRegs, computeRawIntegerVRegs, the
  reference-parameter marks, the writeBarrier hint, JS_GC_ROOTS_BY_USE, KindSource.Assumed) is deleted; an unstated
  register is a compile error. QuoteLang has a distinct `Val`; layouts state field kinds (`[<TaggedValue>]`);
  ClosureConvert carries a callee's result kind on closure calls. Stack-map roots are checked under JS_GC_VERIFY
  (reason 10; a root may already hold a forwarding marker: `gc-root-3e98`). Root slots 46026 -> 46314 (Smis now
  rooted). Bugs found on the way, fixed: loose_eq held its first operand unrooted across valueOf;
  chainToTextAndRelease's code-unit count was traced as a reference; a captured raw int64 was truncated in a 32-bit
  box (now a compile error). Design: CLAUDE.md "What keeps code safe", docs/GC-RENDERING-MEASUREMENT.md.
- `host-arg-kinds` (c5834d51): one host-builtin stub generator (`registerManagedHostBuiltin`, a kind per argument:
  Smi / Ref / Raw, and per result); the buffer copy / append-bytes and timer callbacks do no tag arithmetic.

Baselines on master c5834d51: conformance 891 pass=850 xfail=41; HL pass=436 xfail=448 fail=2 skipped=5; --test sim
333/333, chrome 58/58, dom-fixture 9/13, storage 44/44, jsruntime 440/443; stress (all four) conformance identical,
jsruntime only the 3 IC-counter tests (right values; the gate script exits 1 because its allow-list lacks "named read
IC caches prototype dynamic-map fields"); small-heap 16/16; test-cps 0 FAIL; oracle 0 failing; sweep 237 rows
WRONG=0; repr 304 ok; lang-name TOTAL 1621 (exits 1 on master: BuiltinMetadata, LowerToLowIR).

VM vs .NET (interactive measure): relayout ~5 / ~5 ms, input 5-6 / 5 ms, timer turn 4-6 / 4 ms, cached repaint
0.02 / 0.3 ms, paint 0.21 / 0.15 ms, open at launch 1.13 / 1.20 s.

Next, in order:
1. Investigate React's two first-frame layouts before broader stylesheet scheduling. Scanning class tokens without
   allocation saved 797 ms across both passes in offline replay. Identify the post-paint resource delivery before
   narrowing invalidation; recorded stylesheet/import transport was under 1 ms.
2. Browser correctness: wider Proxy and Encoding API conformance remains open.
3. First open: App.dll-only ReadyToRun improved the five-pair launch repeat (−111 ms paired VM median, +82% App.dll).
   No packaging change. Residual paint and dirty-only shape roots still need attributable evidence.
4. GC areas still exact by convention, not construction: hand-assembled adapters (a lint), managed `withRoots` (a
   verify-mode check); baseline root frames. Optional: type `[<TaggedValue>]` layout fields as `Val`. Fix the stress
   gate's allow-list (third IC-counter test).

## State, 2026-11-18

The VM boundary is closed: no host queries mid-frame. Merged to master (local, each verified as a test merge in
browser-verify with build, lang-name gate, conformance, HL, --test, stress 16384, test-cps, --browse, engine snapshot,
oracle gate, interactive measure, FCS sweep, repr): `shared-code-image` (452924dc: snapshot code pages mapped shared
at a fixed address across VM workers), `heap-slots` (2b77c449: slots/bytes storage blocks, F# arrays on them, 32-bit
lengths), `boundary-resources` (f7148580: images, SVG, iframes, canvas, video cross as completions), `vm-text`
(011bc2fe: font selection, measurement, metrics, shaping in engine/Fonts.fs; PaintHost deleted; font catalog, family
answers and face bytes cross as queries 19-21), `vm-module-init` (80a69646: FCS front-end runs module `do`s and
effectful values as .NET does; SVG draws in the VM), `text-fixes` (097a6376: caret pens, bidi reordered once,
variable-font weights, shared web-font order, size-independent shaping), `vm-oracle-diffs` (876259d8: UA rule origin
in the VM cascade, per-iteration closure cells in ClosureConvert, HtmlDecode as .NET).
Master gates: --test sim 333/333 chrome 58/58 dom-fixture 9/13 storage 44/44 jsruntime 438/441; conformance
891/849/42; HL 435/449/2 fail/5 skipped; stress 16384/4096 status 1 (IC counter tests only); oracle gate sim 82 and
corpus 7 with 0 failing and no allowlist; sweep 232 rows 0 WRONG (regex-replace refused); repr 304 ok. The lang-name
gate fails on master (BuiltinMetadata, LowerToLowIR, LowCodeGen over baseline) and did before these merges.
Then perf, same verification (plus stress 4096, unverified 16384, small-heap; GC_STRESS_FULL=4 for the last):
`vm-cost-attribution` (4ee14b86: interactive measure attributes VM cost by bucket), `fcs-string-concat` (cf259613:
linear String.concat/Join/replicate/filter; python-docs VM leg ~1200 s -> 4.2 s, .NET 3.2 s), `vm-entry-cost`
(1e368bfb: module values live in the world, event-driven drivers, no frame before input, bulk host-buffer copy replacing
the per-byte hostBufferByte, persistent JIT thread; relayout 15.3 -> 10.7 ms, input 25.0 -> 12.6, cached repaint 9.3 ->
4.0, open 4.5 -> 3.5 s, against .NET 5.7 / 4.9 / 0.2 / 1.9), `gc-param-reload` (b6e2c200: root homes reloaded after
`gc_old_alloc` - an allocation larger than the nursery clobbered roots held in registers; also fixed superlinear
ResizeArray growth; `GC_STRESS_FULL`). Under GC_STRESS_FULL=4 jsruntime adds "high-offset heap refs work after minor GC"
(crossed=false). `ref-assembly-refresh` (de35e6d6: Directory.Build.targets copies the F# reference assembly by
timestamp; CopyRefAssembly kept a stale ref/ when the MVID did not change, e.g. FS0039 on `EmbedderModuleRoot`). A tree
built before it may need compiler/obj/Debug/net10.0/ref and refint deleted once.
`js-large-string-bugs` (899c4dd6: the evacuated old space is released only in whole pages inside it - the release
zeroed the start of the next space and lost every global; string/JSON builders in one allocation or one join -
toUpperCase 150k 2.5 s -> 1 ms, small-heap replace and JSON.stringify >300 s -> 25 / 13 ms; large-array length no
longer a GC root; the high-offset test holds under GC_STRESS_FULL). `vm-world-perf` (748471a2: weak identity table
via WeakKeyRecord, stylesheet index reused across layouts, closure group kept in the world, no VM call for a current
repaint, no idle network poll; VM / .NET relayout 7.05/5.50 ms, input 7.02/5.59, cached repaint 0.02/0.31, timer
6.96/5.74, open 3.3-3.5/1.8 s). Master gates now: jsruntime 439/442, small-heap 16/16, sweep 237 rows 0 WRONG.
`string-limits` (one RangeError per cause; 2^24-1 string length checked in Str.create/Str.sub; integer GC roots
masked; unset regex capture is undefined, so conformance is now 891/850/41 and HL 436/448/2/5; jsruntime 440/443).
The 4 MB small-heap init no-collection scope has ~470 bytes to spare: any init growth breaks that gate.
`vm-turn-cost` (2ffc7126: spare document worker ahead of navigation, synchronous pipe transport, one call per
input/turn with its frame; transport per call 0.64/0.93/1.38 -> 0.31/0.29/0.49 ms, open with a ready spare ~1 s;
at launch the spare overlaps only configureVm). Small-heap gate: per-case timer raised (e54ce1f8), it covered the
cold runtime build and failed under load.
`vm-paint-perf` (merged after it: one-copy frame bytes, strided root scan 650 -> 164 us per nursery collection,
font resolution cached, integer shaping key; paint 0.21 vs 0.15 ms - still 1.4x, the font cache sped up .NET too;
left: paint re-breaks lines layout already broke (both engines), the writer's per-byte closure, dirty-only root scan).
`vm-open-cost` (merged: spare at process entry, worker start 2140 -> 328 ms, open at launch VM 3.05 -> 1.13 s vs .NET 1.20 s; left: ~600 .NET methods JIT-compiled in the worker during the first open, ReadyToRun untried). Nothing running.

## State, 2026-11-11

Merged since the 2026-11-04 handoff (each verified in a clean worktree with the recipe below): `fcs-js-sep-3`
(9a68ec0f: separation families 8-11, F# names in compiler/IR + CodeGen 803 -> 214, JS 1945 -> 1661),
`engine-vm-oracle` (1e7b2042: `tools/engine-oracle-gate.sh`, sim suite and recorded corpus VM against .NET; VM
capacity errors fail loudly; `@supports` split fix), `js-forcegc-builtin` (27e14ebe: `__forceMinorGC` is a runtime
global, no name match in BaselineV4). Earlier: `image-fsharp` (d7f780b7), `fcs-empty-string-match` (8096afba),
`platform-dedupe` (1fa4f9b2), `fcs-js-sep-2` (5ddf0b10), `fcs-unicode-char` (bc51d7db). Combined master 9a68ec0f
checked: build, conformance 819/44, HL 405, --test at baseline, stress 16384, test-cps 158, sweep groups render 13/13
unicode 5/5 and repr 38/38, oracle gate sim 82/82 and corpus at its allowlist (2026-11-11).

Same-world DOM cutover is verified: VM pages execute scripts against the actual mutable
nodes used by the typed renderer, without managed DOM handles or a mutation-command ring.
The .NET engine remains the default/oracle. Complete production lifecycle/interaction
checks pass normally, at GC stress 16384 with trap poisoning/verifier 1, and with the
same stress settings on a separately built 4 MB heap image.
Headed pointer input changed the original node from a blue 120 px box to a green
240 px box; identity, synchronous nested execution and HTMLElement identity stayed true,
and two style mutation records were delivered. Screenshots:
`/tmp/browser-shared-dom-before.png`, `/tmp/browser-shared-dom-after.png`.
That headed process reached its one-hour cap and exited.
VM-owned timer selection and the compiled document driver are verified: the 14-case
timer/microtask suite and native script/module-entry CPS checks pass. The rebuilt
production image passes its .NET self-test and complete lifecycle/interaction checks
normally, at GC stress 16384 with trap poisoning/verifier 1, and on a separately built
4 MiB heap image with the same stress settings. Headed pointer input passes too:
`/tmp/browser-vm-driver-before.png`, `/tmp/browser-vm-driver-after.png`;
the headed proof process subsequently reached its one-hour cap and exited.
The driver removes managed parser/task orchestration as well as native timer selection;
the earlier DOM cutover alone did not move scheduling ownership.
Integration also exposed raw getter functions escaping dynamic-map reads. The runtime
and cache repair passes six Node-matched cases on baseline, HL and stressed baseline;
12 focused HL cases pass after removing six obsolete xfail marks. Other HL limitations
remain; this is not a claim about a full conformance run or default-engine readiness.
Recorded clock/resource/input replay passes against a rebuilt production image, normally
and with GC stress, trap-mode poisoning and heap verification. App and typed-compiler builds pass. Native network
checks have one remaining failure: missing `TextDecoder`; two broken completion counters
are repaired, and decoder failures now report rather than timing out. The prior production
lifecycle proof uses the native clock and real local resources, not deterministic replay.
The first replay run exposed cross-world baseline global-binding cache metadata reuse:
world B compilation changed a name offset still used by world A callbacks. The sharing
map is now cleared at invalidation; focused checkpoint checks pass. Compiler-memory
repairs have unblocked the production image under the unchanged 2 GiB/no-swap cap
(1.25 GiB managed): immediate internal fixups and shorter compiler-phase lifetimes.
The complete test-cps runner passes and all 2607 before/after code hashes match.
The rebuilt 18-thunk image matches the .NET oracle; replay and native-clock lifecycle
checks pass normally and with `JS_GC_STRESS=16384 JS_GC_POISON=2 JS_GC_VERIFY=1`.
The separate 4 MiB image producer initially exhausted managed memory in the F# optimizer's
free-variable cache. Releasing that cache at pass exit preserves all 174 FCS output hashes
and unblocks the small-heap image: its .NET oracle, stressed replay and lifecycle checks pass.
The memory cap remains unchanged. Earlier compiler memory repairs are committed as `6481b316`.
The full HL hash capture has two pre-existing property-key coercion failures, unchanged
by the memory repairs (435 pass / 449 xfail / 2 fail / 5 skipped); see the continuation plan.
Replay is committed as `efdf2fb0`. Interactive measurement implementation now uses the
actual browser load/input/paint paths in serial fresh VM/.NET processes, with recorded
scripts/CSS/fonts/images/fetch and clock steps. All 83 checkpoints match exactly,
including display output, framebuffer pixels and shell effects. The managed workload
exposed unhittable painted overflow, click activation on press rather than release,
and thin-DOM timer mutations that did not schedule repaint. Repairs pass the focused
pointer regression and headed screenshot proof (X11 under Xvfb).
VM relayout median is 2.081x .NET; input p95 is 18.567 ms, over the 16.667 ms reference.
This single fixture does not establish cutover readiness. Detailed measurements are
in the continuation plan. Measurement is committed as `edabbc6d`.
Document-worker containment now covers headed, browse and measurement paths. The backend
is committed as `42188203`; asynchronous per-tab ownership keeps document execution off
the UI thread. Actual worker checks pass for fetch completion, input/display, console
rollover, replay timers, crash isolation, deadline termination, fresh-session recovery
and close. All 83 interactive comparison checkpoints still match .NET.
Headed screenshots verify press/release and autonomous timer repaint, JavaScript document
replacement with old-fetch cancellation, and fresh navigation after a nonterminating script.
Background-tab navigation leaves the active tab's URL unchanged. Headless control click,
screenshot and acknowledged exit also pass. Builds and the refreshed 18-thunk image's
ten-operation .NET oracle pass, serially under the 2 GiB/no-swap cap.
The contained measurement misses performance targets: VM relayout median 25.872 ms
(5.217x .NET), input p95 48.923 ms, cached repaint median 12.096 ms. These supersede
the in-process figures above, not the correctness result. VM remains opt-in. Next:
attribute worker/native-service/frame costs before optimizing; this is process isolation,
not an OS sandbox or a default-engine readiness claim.

Closure lowering repair: an unused capturing helper was classified as a closure entry even
though it had neither an environment nor capture parameters. This made the production DOM
quotation fail with an undefined generated sibling-closure variable. CoreToCFG now lambda-lifts
non-environment functions that are not closure-value targets, including dead recursive groups.
Focused executable FunConv checks and a fresh browser runtime snapshot (15 installers) pass
at 2 GiB/no swap. Production cutover verification is recorded above.

Shared-record/callback prerequisites are committed: explicitly annotated F# records are ordinary
JS objects with hidden typed fields; callbacks cross directly between the two language packs.
The shared-object row matches .NET normally and under GC stress, nested allocating callbacks
pass trap mode, and all three existing document-world trace modes pass their renderer checks.
These component proofs preceded the production cutover verification above.

The typed frontend now lowers `invalidOp` and the compiler-generated `CheckThis` guard.
Both preserve `InvalidOperationException` type/message behavior; messages are evaluated once,
and an initialized reference retains its identity. The `exception-values` row matches .NET
with both null and non-null guard inputs, normally and at `JS_GC_STRESS=16384` with
trap mode (`JS_GC_POISON=2`) and heap verification.

Nested closure boxing repair: a later closure could require a box after an earlier assignment
had already been rewritten inside a function body. Sequence prefixes now share the tail's
box, and bodies with nested functions bypass the expression-only closure fast path.
Executable regressions cover both captured initialization and a later update; `test-cps`
passes. Closure validation reports the statement and function rather than repeatedly printing
enclosing IR trees, which previously exhausted the capped diagnostic process.

Assembler memory reduction: adjacent raw encodings are compacted in place after each
function, block references no longer allocate an empty growable array per block, and
placement/relaxation use dense arrays. All seven focused assembler regressions pass,
including byte/relocation equivalence before and after compaction. The full same-world
engine image now builds and matches the .NET oracle (10 operations): 17 thunks,
66,136,960 bytes, 13m11s, peak RSS 2,120,596 KiB, zero swap under the 2 GiB process /
1.25 GiB managed caps. An earlier production lifecycle run exposed an array-backed
collection widened to `seq` and then read as cons cells by the mutable parser.
The parser now retains its concrete detached-child collection and uses indexed
identity searches for its open-element/formatting arrays. Its new typed regression
checks the DOM and parent identities and matches .NET (checksum 7).

The typed front-end now refuses escaping array/ResizeArray-to-seq coercions rather
than corrupting their representation. General live sequence views remain unsupported;
copying a mutable collection at cast time would be incorrect. Direct foreach and
immediate scalar consumers remain supported (focused smoke checksum 1232116);
both array and ResizeArray escaping-view probes fail with the intended diagnostic.
Existing materializing sequence operations retain their concrete source handling
(`Seq.collect` followed by `Seq.toList` smoke checksum 66).
Content comparisons now replace raw-value comparisons in mutation-record and
HTML-namespace dispatch. The complete unstressed production lifecycle and interaction
checks pass, including shared identity/prototypes, nested execution, lexical state,
geometry, mutation records, script failure recovery, navigation, and world isolation.
Hover URLs resolve without rewriting DOM attributes; fragment-only targets stay local.
The full lifecycle under GC trap/verification at 16384 exposed a style proxy setter
fault: target and handler were omitted from the final root bitmap after integer cast
analysis, despite being recognized references. Commit `51dad994` propagates reference
use through signed and unsigned 32-bit conversions without rooting shifted intermediates.
Forced-collection identity regressions and the full `test-cps` run pass. The rebuilt
production image passes the complete lifecycle and interaction checks both normally
and with stress 16384, trap poisoning and verifier 1, including the 4 MB heap image.
Headed rendering and pointer-driven mutation also pass as recorded above.

The inserted-inline-script native entry also bypassed compilation preparation and its
own watchdog: insertion from a timer with a 1 s configured deadline ran until the
external 10 s cap killed it. Native and managed entries now share compilation preparation;
protected native exits release independently owned deadline tokens. Full `test-cps`
passes, including nested ownership, script/compiler/error-factory failures and cleanup.
The rebuilt production image passes the normal lifecycle. The real inserted-script
watchdog reports `native-classic-script timeout=1000ms` and exits 124 in 2.99 s,
instead of reaching the external cap. A focused shared-DOM diagnostic also passes
with trap/verification at 16384; the complete lifecycle subsequently passed too.

Classic-script execution now has a protected same-stack JIT entry: the host consumes
UTF-8 source and compiles it, but never receives JS references or executes the script
through a second managed entry. Native tests cover nested execution, an outer live
object across collection, original thrown values, intrinsic SyntaxError identity and
continuation after failure; they pass normally and with trap/verification at 16384.
Classic global lexical cells are private, traced, world-owned storage, not properties
of globalThis. Earlier-compiled reads/writes see later declarations; TDZ, const,
redeclaration, deletion and checkpoint isolation have executable regressions.
Independent conformance cases now reset their complete world instead of partially
restoring globals. Baseline conformance is 843 pass / 42 xfail / 0 unexpected failures
(885 total); configurable deletion uses the existing object-key coercion layer, and
the non-configurable-property case no longer needs an xfail. The JS runtime gate is
439/441 with only the two established named-write IC counter failures. These are
script-runtime component baselines; broad gates were not rerun for the DOM cutover.

Full-world isolation exposed stale HL inline-cache property-name offsets and permanent
number-cache entries after heap rewind. Both caches now follow the world lifetime.
JIT disposal also clears backend call targets, and snapshot restoration rebinds the
old-space allocation and heap-exhaustion handlers. The isolated HL gate now completes:
425 pass / 455 xfail / 5 skipped, zero unexpected failures. Before these repairs it
overflowed the stack in `next-observes-loop-body-effects` after earlier cases.
The full compiler test suite passes, including native regressions for property reads
and non-integral literals across image/full resets and an allocation larger than the
nursery compiled after JIT replacement.
The complete JS runtime suite also finishes at 439/441 under `JS_GC_STRESS=16384`,
page-protected evacuation and heap verification; only the two established named-write
counter failures remain. This run exposed a computed-write IC key left in evacuated
nursery space: the collector now inspects the packed key word and includes direct-entry
caches whose generic State is unset. Empty conformance selections still warm the
snapshot without stress. A separate seven-check smoke proof verifies navigation
completion accepts primitive strings (including empty strings), does not coerce objects
or boxed strings, and preserves script failures.

Snapshot publication repair: previously the build warned and touched
the output after failure, and engine initialization published a base image before the engine entry was ready.
All three producers now use `Js.Program.buildRuntimeSnapshotAtomically`: cold staging, on-disk key/structure/required
thunk validation, then atomic publication; the engine self-test must match the .NET oracle before publication.
Build targets no longer continue on error or touch outputs. App and FCS runtime snapshot builds passed at
2 GiB/no swap. Bounded probes verified failed writes/callbacks/validation and forced interruption preserve published
bytes/timestamps; actual MSBuild failure propagation and successful retry passed; a fresh app restored all 14 thunks.
The full engine snapshot build now passes at 2 GiB/no swap (4m05s). Earlier attempts exposed validator path
allocation, a redundant immutable label map, the final emitted-code copy, and retained frontend/IR-stage graphs.
The validator is iterative; emission writes directly into its checked final array; lowering-only FCS roots are
cleared in finally; checked-project reuse is operation-scoped; backend stages have explicit non-inlined lifetime
boundaries. No unconditional production collections or cap increase were added.
Focused LowIR checks (including valid/invalid 30,000-node chains), six emitter cases, failure recovery,
custom equality/hash and repeated-entry .NET-oracle checks passed. Diagnostic collections confirm substantially
less retained managed memory; measurements and ownership evidence are in `docs/ENGINE-CONTINUATION-PLAN.md`.
The uninstrumented full build compiled all 1,434 functions and published the 15-thunk engine image only after its
self-test matched the .NET oracle (10 ops). A fresh process restored all 15 thunks and rendered a different fixture:
16 ops on each engine, zero differences. Temporary probes were removed. Broad verification results follow.
The old workaround (delete a stale partial engine snapshot) is only for pre-fix builds.

JS array fix (2026-11-11): invalid constructor lengths and callbacks,
present-undefined/inherited elements and getter reads, length/index coercion, and Array.from mapper validation.
Build + runtime snapshot passed; 13 new cases match Node; focused baseline 17 pass, HL 16 pass / 1 existing xfail,
baseline stress 4096 + poison + verify 17 pass (4 minor collections). These were focused checks, not a full gate.
Details and next steps: `docs/ENGINE-CONTINUATION-PLAN.md`, "Stage 0 verification result".

Typed-array/deletion repair after `2892d5e6` (serial, 2 GiB/no swap): **previously red JS gates now pass**.
Typed-array iterators use indexed runtime lookup; Reflect.deleteProperty removes configurable accessors
without invoking them. The inherited-index fixture verifies cleanup and restores descriptors, not just values.
Baseline conformance: 833 pass / 44 xfail; HL: 419 pass / 453 xfail / 5 skipped; no unexpected failures.
Stress at both 4096 and 16384: 833 pass / 44 xfail; gates exit 0. JS runtime remains 434/436, with only the
two known named-write IC counter failures and correct values. Twenty affected contracts match Node.
No xfail/expectation changes. Direct inherited hasOwnProperty calls still have their existing HL failure.
Build and the 14-thunk JS runtime snapshot passed; the engine snapshot was explicitly excluded.
CPS and engine oracle passed on `3e179a35`, not rerun for this repair. Subsequent JS branch integration is recorded below.
Gate safety repairs are committed in `2892d5e6`: GC runs reuse heavy.sh instead of separate 8 GiB scopes,
and the oracle build uses `-m:1`. Evidence and next steps are in `docs/ENGINE-CONTINUATION-PLAN.md`,
"Typed-array reads and configurable deletion repair".

Static-document VM continuation (`4e2d1ccc` plus generic-call repair `fc2100e2`) was verified in
candidate `1190da55` and merged as `13d5f68e`. It is not the default engine.
`--engine=vm` retains each script-free document's DOM/styles/layout in its own
checkpointed VM world, with byte/scalar host queries and numeric decoded-image handles. Scripts,
`srcdoc` and unusable images take explicit .NET fallback; no JS-in-VM DOM driver is claimed.
Production image build/self-test, focused FCS regressions, CPS, both JS conformance tiers,
aggregate suites at baseline and ordinary/poison/trap VM lifecycle checks passed as recorded in
`ENGINE-CONTINUATION-PLAN.md`. The aggregate exit remains 1 for the five established failures.
Integration found and repaired collector card-cover clearing, physical closure arity, typed
reference-parameter rooting and mixed direct/closure lambda lifting. The clean candidate's full
FCS sweep is 211 green / 1 established Regex refusal / 0 WRONG. Oracle sim is 82/82; all seven
corpus cases meet unchanged allowances. Its rebuilt image also passes lifecycle stress 16384
with page-protected evacuation and heap verification. Serial builds/probes used at most 2 GiB,
no swap and no Python; the image producer ran separately from MSBuild to fit that cap.
Headed screenshots verified decoded images, fonts, iframe content, zoom/media-query reflow,
scrolling and VM → .NET script fallback → VM navigation. The browser subsequently stopped at
its one-hour deadline; no verification failed.

VM-owned interaction now extends that static-document path: hit testing, hover/active ancestors,
focus traversal, text selection/copy, link activation and fragment scrolling remain in the VM.
The shell exchanges input/results through byte chains, without a managed DOM/layout mirror.
The app build, typed-front-end check, fresh image/.NET self-test and expanded lifecycle gate pass;
the lifecycle gate also passes `JS_GC_STRESS=16384 JS_GC_POISON=2 JS_GC_VERIFY=1`.
Headed screenshots verify hover, focus, drag selection without navigation, fragment scrolling,
fixed-link navigation and zoom-adjusted pointer navigation. The browser was left running under
a one-hour deadline. Compilation remains serial at 2 GiB/no swap; image production now uses
`DOTNET_GCHeapHardLimit=0x50000000` inside that cap. Broader suites were not rerun for this slice.
Details and evidence: `ENGINE-CONTINUATION-PLAN.md`, “VM-owned interaction”.
Next is same-world JS/direct VM DOM access; script-bearing pages still use explicit .NET fallback.
The shared cascade's ignored custom `transform-origin` is an existing renderer limitation.

New shared-host finding: HTTP images with `Cache-Control: no-store` render as placeholders in
both VM and .NET paths. `HttpFetch.fetchToFile` returns a cache path that was not populated.
Cacheable HTTP images render correctly through the VM host. This transport defect remains open.

Verification queue, one at a time (see the note on parallel runs at the end of the recipe):

| Branch (worktree) | Tip | State and next step |
|---|---|---|
| `js-correctness-1` (browser-jsfix) | 6a89b5fb | Merged as `f8376828`; source matches verified candidate `e4366681`. Fresh build, conformance 841/43, HL 424/455/5 skipped, aggregate suites at baseline, stress 16384 and CPS passed. Full FCS sweep: 200 green / 1 known Regex refusal / 0 WRONG; repr 304/304; both browse checks completed without script errors. Baselines updated. Details in ENGINE-CONTINUATION-PLAN.md. |
| `fcs-lower-ascii` (browser-low) | db055439 | Merged as `fab9ba6`; source matches verified candidate `ef94cd29`. Fresh app/FCS builds, conformance 841/43, HL 424/455/5 skipped, aggregate suites at baseline, stress 16384 and CPS passed. Full sweep: 200 green / 1 known Regex refusal / 0 WRONG, including all five Unicode rows. Both browse checks completed without script errors. Details and exclusions in ENGINE-CONTINUATION-PLAN.md. |
| `picture-srcset` (browser-pic) | 2e9b9fc9 | Merged as `b8fca222`; source matches verified candidate `2132a47b`. Fresh app/FCS/engine-snapshot builds; conformance 841/43, HL 424/455/5 skipped; sim 320/320, other suites at baseline; stress 16384 and CPS passed. Full sweep 201 green / 1 known Regex refusal / 0 WRONG. Engine oracle sim 82/82 and corpus at unchanged allowlists. Both browse checks and headed fixture at 1x/2x passed. Sim baseline updated to 320. Details in ENGINE-CONTINUATION-PLAN.md. |
| `fcs-oracle-bugs` (browser-bugs) | 9fec77e8 | Merged verified candidate `96b3cd6d` as `b9b4c3ad`, including React allowance removal. Fresh app/FCS/engine snapshots; conformance 841/43, HL 424/455/5 skipped; aggregate suites at baseline; stress 16384 and CPS passed. Full sweep 204 green / 1 known Regex refusal / 0 WRONG. Oracle sim 82/82; corpus passes with React differences 2627 -> 0. GitHub/Python docs still refuse at 65534 elements, unchanged allowances. Both browse checks completed. |
| `gc-stress-2048` (browser-raw) | 04523810 WIP | Diagnostics only, do not merge. Repro `x2.js` fails at JS_GC_STRESS=1400; stale callee after one collection requested from `B_microtask_enqueue+0x369`. |

FCS compiler bugs found by the oracle (repros in experiments/fcs-renderer/src/FSharpRenderFixesBench.fs, fixed on
`fcs-oracle-bugs`, verified in candidate `96b3cd6d` and merged as `b9b4c3ad`; descriptions below are the pre-fix behavior):
1. `stringArraySeparatorSplitBench`: `String.Split(string[], options)` returns the input whole (TypedLower's Split passes
   the array where the helper expects a string, `charOrString args.Head`).
2. `floatParseInvalidBench`: float parsing is JS parseFloat-like: `Double.TryParse "100%"` is true with 100, `float ""` is
   NaN instead of throwing. react.dev: `<svg height="100%">` gets 100px.
3. `mathRoundMidpointBench`: `Math.Round(x, MidpointRounding.AwayFromZero)` compiles as `Math.Round(x, 1)` (the enum
   constant taken as digits): rgba alpha 0.7 gives 178, not 179.
Also open: typed `compare` of two strings where one is a proper prefix of the other gives the right sign, not .NET's
exact value; culture ignore-case compares fold to lower case (no collation); two off-by-default ASCII
`s.ToLower() = "lit"` rewrites (JS_FSHARP_STRING_EQ_LOWER_LIT_BUILTIN, JS_HL_LOWERCASE_LITERAL_TESTS).
Parameterless `s.Split()` is covered by the verified candidate's split row. The VM's 65,534-element
fixed-array limit (github CSS tokens, python-docs display list) remains for heap-layout unification (queue item 0).

Verification recipe (what each merge above went through). In `~/Dev/browser-verify` (or `-verify2`): `git checkout
--detach master && git merge --no-ff <branch>` (a test merge; never verify in the agent's worktree), print head and dirty
count at start and end, every step through `tools/heavy.sh` in the background, and STOP if the app build has an error
(otherwise the gates run stale binaries and look green). Steps: `dotnet build app/App.fsproj`; `python3
tools/lang-name-gate.py`; `--suspend-conformance-test` (and `SUSPEND_TIER=hl`); `--test`; `tools/gc-stress-gate.sh 16384`;
test-cps (build test-cps/Test.fsproj, then `JS_SNAPSHOT_AUTO=0 dotnet run --no-build --project test-cps/Test.fsproj`);
build experiments/fcs-renderer/FSharpLayoutCompiler, then `experiments/fcs-renderer/sweep.sh` (heavy.sh -t 10800 -m 10;
about 95 minutes, render:flexCacheBench alone about 5); `--browse` a page or two without script errors. For a mechanical
compiler change also `tools/output-hash.sh` on master and on the test merge, then `--compare`. For engine/ changes also
`dotnet build app/App.fsproj -p:EngineSnapshot=true` and `tools/engine-oracle-gate.sh` (once merged). For a visual change, a
headed screenshot (Xvfb :97, CLAUDE.md "Visual Bug Workflow"). Merge with `--no-ff`, results in the merge message.
Run one verification at a time on the default 4 heavy slots: other sessions on this machine have their own heavy.sh
whose jobs these slots do not count, and on 2026-11-10 three runs with `HEAVY_SLOTS=6` beside their builds ran the
machine out of memory and the system killed them all.

Order: the verification queue above, top to bottom, each on top of the previous merge; then engine-in-VM step 2
(script-free pages), separation family 12 (F# CSE rules in LowIROptimize), gc-stress-2048.

Per-area detail lives in the documents named here; this file is the index and the queue.

Concrete continuation plan from the 2026-11-11 JS/runtime review:
`docs/ENGINE-CONTINUATION-PLAN.md`. It preserves the verification queue above, then orders semantic contracts,
checked GC/call effects, backend separation, storage unification, and the document-world cutover with exit gates.

The destination and the roadmap toward it are in `docs/ARCHITECTURE-BOUNDARY.md`; the roadmap's order overrides the queue below
wherever they differ. The collector measurement, FCS text throughput and the FCS / JS separation come before rendering fixes.

## Where each area stands

- **GC** (CLAUDE.md, GC section). Roots are precise by construction in LowIR-compiled code (stated value kinds,
  2026-11-21; see State). Gaps 3 (unchecked allocation builders) and 4 (the dyn-prop side table, deleted) are
  closed; symbol keys already used an id, not an address (the 2048 note about them was stale). Managed code holding JS
  values across JIT calls has one helper, `Js.Runtime.Roots.withRoots`; trap mode at 4096 (cold start) on the DOM fixture
  and surface suites and on a lobste.rs browse finds no other site. Stress gate green at 4096, 16384, 65536; DOM leg green
  at 65536. 2048 and the DOM leg at 4096 fail as they did before this work: see the queue.
- **JS engine cleanup** (`docs/ENV-FLAGS.md`, Status section). The engine reads 250 environment flags, down from 370.
  Dead IR kinds, the contification pass, orphaned modules and microbenchmark instrumentation are deleted.
  Remaining: registered builtins nothing calls, and the 2026-05-26..06-08 special cases (DOM selector caches, custom-element caches, string-add fast paths) not yet reviewed.
- **Suspension** (`docs/SUSPENSION-DESIGN.md`). Generators and async run on baseline activations (S0-S5 done).
  Remaining: S6 (async generators, for await), top-level await.
- **FCS** (`docs/FCS-TYPED-FRONTEND-PLAN.md`, dated status section). The legacy untyped front-end is deleted (branch
  `fcs-legacy-delete`, B4); `sweep.sh` compares .NET with the typed front-end. Two rows are refused, loudly, as they
  always were: `environment-default` (Stopwatch) and `regex-replace` (Regex is JavaScript-domain builtins); the old
  sweep never counted them. `environment-default` is fixed (`fcs-text-speed`). Dictionary, HashSet and PhysicalHash are
  hash tables, Set and Map balanced trees; unicode-mini 79%, full-stack 28%, shaper parse rows 65%. Below target:
  bidi 28%, opentype-binary-reader 24%, opentype-font-load 17%.
- **Shell.** The browser applications use the standalone Platform and Wisp packages from Forge.
  The main shell uses Wisp for the chrome, menus, settings, DevTools and the embedded PDF viewer.

## Queue (known bugs and next work, roughly by priority)

000. Reddit parity leftovers (2026-12-10):
   - A property read of null / undefined throws ONE pre-built TypeError per kind (context slots
     TypeErrorNullValue / TypeErrorUndefinedValue): two throws give the same object (`e1 === e2`),
     the message lacks Chrome's `(reading 'x')`, and its `stack` shows the frames of the last
     throw that captured them. A read inside an async function captures none, so reddit's four
     `Uncaught (in promise) TypeError: Cannot read properties of undefined` have no usable stack.
     Fix: allocate the error at the throw (key + frames) in the BaselineV4 / Compile.fs throwers and
     LowerToLowIR `coercibleReadWrapper`; wait for jit-perf (BaselineV4 rewrite) to land first.
   - structuredClone is the identity (ThinDomRuntime), and so is MessagePort.postMessage's data.
   - RegExp lookbehind ((?<= / (?<!) is parsed as a non-capturing group of literal text: it never
     matches, silently (js/Runtime/BuiltinRegistry.fs regex_compile).
   - Not EventTargets yet: performance, screen, screen.orientation, visualViewport, document.fonts,
     navigator.connection, navigator.mediaDevices, speechSynthesis, TextTrackList; no BroadcastChannel / Worker.
   - An unhandled rejection that a timer task queued before the notification handles is still
     reported (Chrome runs that timer first and reports nothing).

00. Site faults found in the checks before ring-removal step B1 (2026-12-06, headed at 1024x768;
   the same on the VM and on .NET, so not VM gaps; after B1):
   - developer.mozilla.org/en-US/docs/Web/HTML: three module scripts throw a SyntaxError with an
     empty message while the module graph runs its effects, on both engines:
     `static/client/4585.4c6fa4559c9414f8.js` (count=1), `static/client/1216.adee8e88502c83c4.js` (count=1),
     `static/client/index.26d40b4e7861701c.js` (count=5). The log line:
     `Uncaught JavaScript exception in module-graph/effects count=1: ... detail=value=SyntaxError name=SyntaxError
     message= missingGlobalName=undefined stack=undefined`. The page renders its server HTML.
   - en.wikipedia.org/wiki/Web_browser: the contents box (the sidebar table of contents) overlaps the
     article heading. Layout; no script error.
   - excalidraw.com: blank page. `https://excalidraw.com/assets/index-BOINNMrC.js` does not compile:
     `Uncaught SyntaxError: Classic script compilation failed` (no position or message from the
     compiler). Everything else on the page waits for it.

0a. VM engine, found and not fixed (2026-11-18):
   - Discovered sibling stylesheet fetches now overlap in bounded groups. The first frame and parser-blocking
     scripts still see sheets in source order. Imports remain on the existing dependency path. See
     `ENGINE-CONTINUATION-PLAN.md`, "Stylesheet critical path in the document worker".
   - Paint code embeds the shape table base 0x540000000000 (12 sites in Browser_Paint_paintBoxWithContext).
   - Hash-table bucket cap 2^15 can be raised now that arrays have 32-bit lengths (measure first).
   - In the VM, JS reads of `img.complete` see "loading" until the next checkpoint; a new font family resolves at the
     next settle point, so a measure in between uses the stand-in face.
   - The SVG renderer turns any non-OOM exception into an empty draw; top-level pattern `let`s are not lowered by the
     typed front-end (none in the engine today).
   - Text: synthetic bold over a variable face stays at wght 400; MVAR/GPOS variations not applied; form values are
     measured in logical order; variable instances are filled as outline paths on the host (Rbt.Renderer has no
     variation coordinates).

0. Finish the branches in the handoff table above. After stress-2048: the heap-layout audit and unification
   (docs/HEAP-LAYOUTS.md, one layout per purpose), which also lifts the 65,534-element array limit the VM engine hits on
   docs.python.org. Engine-in-VM continues per docs/ARCHITECTURE-BOUNDARY.md (agreed: script-free pages first; cutover
   at 1.25x of .NET).
   Responsive images (branch picture-srcset): `<img srcset sizes>` and `<picture><source>` select their source in
   `engine/ImageSource.fs` (x and w descriptors, `sizes` with media conditions and calc(), `type` support = what Rbt.Image
   decodes plus SVG, so AVIF sources are skipped). Selection runs when the box tree is built (the box's `src` is the
   chosen URL, so layout, paint and the DOM bridge's load all agree), with the layout viewport and the zoom as the device
   pixel ratio; a resize or zoom re-selects only where layout rebuilds the img box (no dedicated re-selection hook).
   `img.currentSrc` is not exposed.
1. GC: generational collector merged (e375b126), raw-data payloads (5b01dcc6). Next: incremental or idle full collection.
   Found and not fixed (all also on master before the gap work):
   - stress 2048: `function-length-with-defaults-and-rest` and `Map backed module registration stores derived class
     expression` fail with `Cannot read properties of undefined`; trap mode: a stale callee in `fn_apply` (CLAUDE.md).
   - DOM leg at 4096: `Scheduler-style timer callback drains hot job records within budget` exceeds `icSlow < 512`.
   - Bounded raw bumps kept on purpose (their callers do not expect a collection): an object's first dyn map, a function's
     lazy `.prototype`. Hundreds in a row with no checked allocation between them eat into the 64 KB reserve.
2. FCS: (`render:flexCacheBench`, the whole layout engine, is green on master: about 5 minutes a run, most of a sweep's time.) Inline `ResizeArray` allocation
   and reads; `regex-replace` stays refused on purpose.
3. Cleanup: the remaining items in docs/ENV-FLAGS.md Status. (`__forceMinorGC` is no longer matched by name: it is
   the global function `force_minor_gc` of the runtime bootstrap, js/Compile/Compile.fs `initializeGC`.)
4. Correctness, found and not fixed:
   - HL: arithmetic on an object calls `toString` but never `valueOf`; `-"1.25"` gives `-1` (`js_mul_slow` parses
     integers only); a getter read in a top-level loop gives `undefined`;
     `keyword-named-methods-and-properties` (an accessor named `get`) is an HL xfail.
   - repros still failing: `tests/repro/number-wrapper-object-valueof-crashes.js` (hangs),
     `tests/repro/string-to-number-long-digit-strings.js`. The array-expando relocation repro now matches Node.
5. Performance: primitive-receiver method calls about 12-20% slower than before the iterator work (cause not found);
   `concat` +18%, `'' + n` +7%; layout of react.dev (about 30 s).
6. Rendering: a minimized Lobsters title/tag fixture exposed excess narrow-width spacing, now fixed by matching
   middle-aligned inline-block extents to placement. The historical overlap/word-spacing report did not reproduce
   in that fixture. react.dev text (WOFF2 glyf transform, `tests/repro/react-dev/truetype-woff2-webfont-no-outlines.html`)
   draws in its own fonts since Rbt.OpenType.Core 0.1.6.
7. Regex engine gaps (sticky flag, named groups, exec index/input); core-js still replaces 14 natives, mostly the
   RegExp family.
8. Suspension S6 and top-level await.
## Compiler handoff — `a14566b575`

Stack-safe JS baseline compilation is within 6% of the pre-conversion median on deferred React DOM and jQuery; eager React is 14% slower. No conformance outcome changed. The open item is compiler allocation and CPU cost, not a larger stack. [Measurements and verification](COMPILER-STACK-SAFETY-PLAN.md#js-baseline-cost-after-removing-the-enlarged-compiler-stack).

