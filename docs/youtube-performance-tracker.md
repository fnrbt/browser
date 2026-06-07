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
