# YouTube JS Runtime Frame Tracker

Objective: restore YouTube decoded/rendered video frames from browser navigation with acceptable latency.

Current priority loop:

1. Validate focused JS/browser surfaces after each narrow correctness change.
2. Probe YouTube navigation/startup/frame progress.
3. If progress is blocked by startup latency or flakiness, switch to snapshot/base heap image robustness.
4. If progress is blocked by runtime/browser behavior, switch to the smallest failing focused regression.
5. Keep alternating correctness and performance based on the current blocker.

## Open issues

- [ ] Full JS runtime suite is not cleanly revalidated.
  - Last known blocker: repeated snapshot reload failures with `MAP_FIXED_NOREPLACE failed at desired base ...`, causing cold runtime builtin compilation on every reset.
  - Latest accidental broad `--test` run completed with 224/241 passing and 17 failing, dominated by Promise scheduling/rejection, MessageChannel callback dispatch, dynamic import wrapper, one high-offset GC check, and one accessor descriptor check.
  - Need a clean full run after snapshot/base image fixes.

- [ ] Snapshot/startup path is too slow and flaky in-process.
  - Cold init probes remain around 18-20s.
  - Snapshot load helps only when fixed-address JIT region remap succeeds.
  - Need robust repeated test/browser-world startup without falling back to cold builtin compilation.
  - Current progress: a YouTube player crash exposed a stale process-local callback immediate in snapshotted `fn_apply`; `compile:fn_apply_bad_trace` is now included in the snapshot external-target patch table and covered by focused regressions.

- [ ] Base heap/runtime image construction must be robust enough for navigation latency.
  - Disk snapshots should remain code-only unless shape/name/validity/heap bytes are restored together.
  - In-memory base image cloning must include heap/context/shape/validity state consistently.

- [ ] QuoteLang tail-position fix needs broad regression coverage.
  - The spread regression is fixed.
  - The statement-compilation blast radius covers all QuoteLang builtins and needs full JS/browser coverage.

- [ ] YouTube must be verified back to actual decoded/rendered video frames.
  - Current milestone is not just page/script completion.
  - Need navigation-start-to-first-frame timing and visual/media evidence.
  - Current live probe after the async stub, top/parent aliases, Intl shims, and dynamic-script fetch-error containment no longer aborts script #10/#11 with the previous TypeErrors.
  - Latest YouTube probe still renders a black screenshot, does not reach MSE/media traces, and reports `app=0`, `pm=0`, `watch=0`, `video=0`, `bodyKids=8`, and `ytInitialData=undefined`.
  - Current focused blocker: player/app bootstrap is not creating the expected DOM/video subtree. The malformed Closure module URL is fixed, and diagnostics now show `yt.player.Application.create` exists while `writeEmbed` is absent at the final probe. A reduced baseline-v4 check exposed that uncaught missing/non-callable calls can be returned to the host as ordinary values instead of surfacing as script errors; regression and fix are in progress before the next YouTube probe.
  - Latest blocker after async OSR work: ytembeds hits optional-call `await` moved into a synthetic non-async wrapper, and player/base scripts hit missing `JsIRToHL` exponentiation lowering.
  - Follow-up blocker from the optional-call regression: B4 and CPS could attach await-resume descriptors by cursor order instead of canonical JSIR function identity for anonymous class-method functions. The flat descriptor fallback is removed so missing matches do not silently attach the wrong continuation.

- [ ] WebAnimations is still an incomplete browser model.
  - Hidden-slot storage exists for animation/timeline/keyframe state.
  - Need behavior coverage for timer/frame hooks, computed timing, style application, finished promises, and YouTube animation patterns.
  - Current progress: reverse playback/fill behavior has been tightened and covered by the focused WebAnimations check.

- [ ] Runtime-created JS source snippets are not fully eliminated.
  - Generated inventory currently reports no managed heap/value/object/re-entry violations.
  - Remaining runtime JS source compilation hits still need audit/burn-down.
  - Primitive managed callback registrations still need classification into legitimate host/page entrypoints vs runtime-created source workarounds.

- [ ] Dynamic Function is intentionally incomplete.
  - Current behavior returns an inert generated function.
  - Real source compilation remains blocked on primitive-buffer/IPC design.

- [ ] Dynamic import is intentionally incomplete.
  - JIT-side wrapper resolves.
  - Real module loading still needs host IPC/buffer plumbing.

- [ ] Async/await semantics are intentionally incomplete in baseline-v4.
  - Baseline-v4 must execute the synchronous outer async body until an actually unresolved `await`, then transfer to a CPS/Linearity await-resume continuation while the request/promise is pending.
  - Await location must be position-independent: canonical JSIR frame origins, not source syntax shapes, define locals, args, captures, eval stack, control stack, pending value, and exception continuation.
  - Current work replaces the source-shape await scaffold with descriptor-driven CPS continuation attachment gated by `JS_BASELINE_AWAIT_OSR_SCAFFOLD=1`.
  - Current focused progress: `async-tier-up-complex` passes through the browser callback surface with descriptor-driven B4-to-CPS await resume.
  - Remaining risk: broad JS runtime validation still fails existing strict-v4 Promise/event-dispatch surfaces, and startup/snapshot robustness still gates full-suite confidence.

- [ ] WeakMap/WeakSet are compatibility-level only.
  - Backing arrays are hidden-slot based.
  - They are not true ephemeron/weak storage.

- [ ] Typed-array/bootstrap object shape has stopgap pieces.
  - Managed decoding/writing is gone.
  - Bootstrap object shape is still temporary.
  - Current YouTube player bootstrap now reaches the typed-array name setup after the BigInt, optional-call, and sloppy-this fixes.
  - Added focused split-result/array-prototype regression coverage for the `"Int8 ...".split(" "); aa.push(...)` pattern before continuing the player probe.
  - Player diagnostics now show the initial `g.zr("embed", class extends g.SU { ... })` area is not a simple `String.split`/`Array.push` failure. `g.zr`, `Bw`, `Bw.get`, `Bw.set`, `g.SU`, and `Object.setPrototypeOf` are present at the call site; a stubbed `g.zr` is entered, so the TypeError counter around that generated class/register statement is at least partly nonfatal or stale.
  - Added focused Map-backed derived-class registration regressions for the YouTube module-registration shape before returning to the live/local YouTube probe.
  - Added focused module-loader cleanup regressions for rest arrays, spread-from-filter, `Array.prototype.forEach`, `Function.prototype.apply`, Promise scheduling, method-receiver cleanup calls, forced deferred/lazy baseline-v4 bodies, and the ytembeds-style nested error callback that spreads a captured `let` array before returning to the live YouTube probe.

- [ ] Large generated JS expressions can overflow the F# lowering stack.
  - A synthetic 2500-term left-associated `+` expression stack-overflowed in `JsAstToJsIR.lowerExpr`.
  - This is separate from the current YouTube player reducer because an equivalent flat-statement capture probe compiles and runs, but it needs a lowering robustness fix before broad generated-code coverage is considered clean.

- [ ] Structured clone is removed rather than reimplemented.
  - If needed, reimplement as a QuoteLang/JIT job over primitive/shared-buffer payloads.

- [ ] DOM/media/browser regressions need clean coverage after the JS runtime merge.
  - Boundary shape is improved: primitives, handles, ring messages, immutable buffers.
  - Host handle lifetime/refcount behavior and media/DOM mutation paths still need comprehensive e2e coverage.
  - Current progress: MediaSource bridge coverage now checks MSE create/attach/append/end/play/pause host counters, audio SourceBuffer filtering, valid video byte transfer, ArrayBuffer and offset typed-array byte transfer, append-before-attach open triggering, early `play()` replay after later MSE attach, stale bridge-session reset on new DOM contexts, independent multi-video MSE sessions, decoder metadata/frame counters, and colored video pixels in the rendered content framebuffer.

- [ ] Global access performance remains a likely YouTube latency lever.
  - Previous global IC gave a large synthetic speedup but was disabled after accessor/globalThis recursion.
  - Need a safe global binding IC population strategy that does not invoke accessors from the slow path.

- [ ] v4 webcomponents execution has a known slowdown.
  - `webcomponents-all-noPatch.js` times out under v4 while v3 runs faster.
  - Relevant to YouTube/polymer/webcomponents startup latency.

## Fixed or currently good

- [x] Managed-to-JIT re-entry inventory is at zero.
- [x] Raw JS value callback crossings are at zero.
- [x] Managed JS value decoding is at zero.
- [x] Managed JS object allocation is at zero.
- [x] Managed heap/property/global access is at zero.
- [x] Spread, `Array.from`, iterator stepping, hidden slots, and corrected Polymer fixture pass focused checks.
- [x] WebAnimations reverse playback now starts at effect end and reverse finish applies the first keyframe.
- [x] Controlled MediaSource navigation can decode and render a visible video frame from an inline GIF stream.
- [x] BigInt compatibility shim is present enough for YouTube int64 helper bootstrap patterns.
- [x] Optional chaining method calls preserve their receiver across named, computed, and optional-member call forms.
- [x] Sloppy plain calls substitute global/window `this` while strict calls preserve `undefined`/`null`.
- [x] Arrow functions lexically capture `this` through Promise executors, nested arrows, and deferred baseline-v4 bodies.
- [x] Snapshotted `fn_apply` patches its process-local bad-call trace callback on reload instead of jumping to a stale delegate address.
- [x] `String.prototype.split` results retain `Array.prototype.push` in strict baseline-v4 and browser callback-surface regressions.
- [x] Map-backed module registration stores derived class expressions in strict/runtime and browser callback-surface regressions.
- [x] YouTube module-loader cleanup shapes preserve rest arrays, spread arguments, `forEach`, apply forwarding, Promise scheduling, method receivers, deferred/lazy baseline-v4 bodies, and captured-`let` module-loader error callbacks in focused regressions.
- [x] MediaSource pending-play ordering now survives play-before-attach/play-before-open and starts deferred stream decode once data arrives.
- [x] Media bridge runtime state is reset on new DOM contexts, preventing stale node-handle/session mappings across navigations.
- [x] Window global aliases now expose `window.top`, `top`, `window.parent`, and `parent` in browser callback-surface regressions.
- [x] Browser Intl compatibility now provides enough `Intl.DateTimeFormat` and `Intl.NumberFormat` surface for the current YouTube ytembeds bootstrap path.
- [x] Dynamic script external fetch failures are contained and marked on the script node instead of aborting the caller stack.
- [x] Dynamic script fetch failures now dispatch script `error` events, expose `readyState=complete`, preserve caller continuation, and avoid false `load` events.
- [x] URL-bearing element IDL getters now resolve `script.src` and `a.href` to absolute URLs while preserving raw `getAttribute()` values, covering the Closure module-loader `base-js.src` parse shape.
- [x] Media bridge regressions cover pending play, session reset, byte transfer forms, append-before-attach/open, multi-video isolation, decoder counters, and painted frame pixels.
- [x] Focused async await-OSR browser regression `async-tier-up-complex` passes after canonical call operand lifting and B4 env-slot box aliases.
- [x] Media bridge regression gate revalidated under strict boundary mode after the await-OSR work; byte forwarding, lifecycle, YouTube-like live stream replacement, decode, and painted frame coverage pass.
- [ ] Primitive fetch/XHR request URLs must resolve against the page URL before host dispatch.
  - Latest YouTube trace showed `//googleads...`, `/youtubei/v1/log_event?...`, and `//www.youtube.com/api/stats/qoe?...` failing in the host with invalid non-absolute URI errors.
  - This leaves the player in an early error path before any video element/media bridge traffic.
  - Regression added: `fetch-relative-urls` covers root-relative fetch, protocol-relative fetch, and root-relative XHR.
- [ ] Destructuring assignment must preserve lexical `this`.
  - With a valid external embedder referrer, YouTube progressed into player format construction and failed on `[this.itag, this.X] = this.id.split(";")` because the parser-generated destructuring-assignment IIFE lost constructor `this`.
  - Regression added at baseline levels 24 and 56 for generic method `this` and YouTube-shaped class-constructor `this`.

## Validation log

- 2026-05-28: Implemented the first body-resource step toward lazy assembled buffers. Fetch response events now send a separately retained JS body-chain ref; completed fetch queue refs are released after event dispatch; QuoteLang Response stores either materialized text or the owned chain id in the existing hidden `responseBody` slot instead of a page-visible property or second hidden slot. `Response.text()`/`json()` lazily decode and release the body ref, `Response.clone()` retains a second tracked ref, and `Response.arrayBuffer()` transfers the chain into a hidden chain-backed buffer marker. `SourceBuffer.appendBuffer()` detects chain-backed ArrayBuffer/view inputs and retains the host chain directly for media append when the full chain is used, falling back to slice assembly otherwise. Added focused regression `fetch-arraybuffer-mse` and included it in `mse-media-bridge-regression`.
- 2026-05-28: Fetch body/media buffer design note. Keep the full NIC-to-video-decode path in view:
  - Network receive should create immutable host buffer segments/chains without assembling large strings.
  - Fetch completion should enqueue a lightweight Response body resource and avoid decoding or copying until an API demands it.
  - `Response.text()`/`json()` can lazily assemble/decode as the compatibility path.
  - Lazy assembly specifically means `Response.arrayBuffer()` returns a segmented/chain-backed ArrayBuffer representation that contains host immutable buffer-chain slices and only materializes/swaps to mutable inline JS storage at the last moment when required, for example typed-array/DataView mutation or an API demanding contiguous mutable bytes.
  - `Blob` should be able to share the same body resource/segment chain and lazily assemble only for text/FileReader APIs.
  - `ReadableStream` should expose chunks over the body resource rather than forcing whole-body assembly.
  - `SourceBuffer.appendBuffer()` should detect chain-backed ArrayBuffer/typed-array/blob/body resources and retain/transfer the host chain directly into the media bridge.
  - Media bridge should write or hand off chain segments to decode with minimum copies; current `readImmutableBufferChain` assembly is a fallback, not the target.
  - Lifetime model: explicit release on consume/cancel/transfer/clone plus realm cleanup now; add an internal non-resurrecting JS-heap cleaner for unreachable unconsumed body resources.
  - Short-term implementation can use an internal body resource plus chain-backed ArrayBuffer markers for the MSE path; medium-term should make this the general ArrayBuffer backing abstraction with inline mutable data, host immutable chain slices, segmented slices, and copy-on-write materialization.
- 2026-05-28: Current YouTube referrer path no longer dies in the no-referrer `Cg(undefined)` overlay path. `writeEmbed()` runs and `yt.player.Application.createAlternate` returns an internal API object with playback methods, but navigation still stops before `<video>` creation or media fetches. Timer tracing shows app construction happens inside a long timer callback (~3.8s in a cold probe) and leaves overdue host timers/fetches when the browse wait is wall-clock bounded. Added an explicit event-loop budget pump, browse-wait settle ticks, and focused regression `timer-long-followup` for long timer callbacks that schedule follow-up startup work.
- 2026-05-27: Tracker created from the current known JS/YouTube issue list. Validation restart pending.
- 2026-05-27: Paused YouTube probing to fix proper tier-up/OSR at unresolved `await`: B4 should attach descriptor-based CPS await-resume continuations from canonical JSIR/Linearity frame origins, not syntax-specific await lowering.
- 2026-05-27: Focused WebAnimations validation initially found an unsupported QuoteLang typed quotation from `abs playbackRate`; fixed by using explicit sign handling.
- 2026-05-27: Focused WebAnimations validation then exposed timer/report ordering fragility under overdue timers. Increased QuoteLang timer pump budget from 32 to 256 tasks and made the focused test wait briefly for the nested zero-delay observation before reporting.
- 2026-05-27: `--dombridge-callback-surface-test web-animations` passes. Snapshot reload succeeded in a fresh process with patched external call targets, restored QuoteLang runtime extension thunks, and `init total=333ms`.
- 2026-05-27: Media bridge implemented for MSE create/attach/append/end plus media play/pause. Focused `mse-media-bridge`, `mse-sourcebuffer`, `mse-blob-video`, and `web-animations` checks passed before the decode-paint regression was added.
- 2026-05-27: Controlled WebM MSE fixture decoded frames from navigation, but the sample was visually black and did not prove rendered video pixels.
- 2026-05-27: Fixed the media bridge attachment key from JS host handle to mutable DOM node id; controlled inline GIF MSE navigation then decoded frames for node id 6 and rendered a red video rectangle in `/tmp/browser-video-gen/renders2/browse-initial.png`.
- 2026-05-27: Snapshot reload still has fresh-process fixed-address conflicts. A parallel focused run hit `MAP_FIXED_NOREPLACE failed at desired base 0x79901C000000`, fell back to cold init, and rewrote the snapshot.
- 2026-05-27: `dotnet build app/App.fsproj -v minimal` passes after the media bridge regressions, with only existing incomplete-pattern warnings in `SimTests.fs`.
- 2026-05-27: `--dombridge-callback-surface-test mse-media-bridge` passes with snapshot load `init total=355ms`; media trace shows MSE create, attach to DOM node id 3, two video appends totaling 147 bytes, end, play, and pause.
- 2026-05-27: `--dombridge-callback-surface-test mse-decode-frame` passes with snapshot load `init total=331ms`; decoder trace shows metadata `32x32`, two decoded frames, EOF, and the test asserts colored video pixels in the content framebuffer.
- 2026-05-27: Fixed YouTube script bootstrap blockers for missing BigInt compatibility, optional-call receiver loss, and sloppy plain-call `this` binding; focused `bigint-compat`, `optional-call-receiver`, and `sloppy-this` callback-surface checks pass.
- 2026-05-27: Added split-result array prototype regressions after player diagnostics pointed at the typed-array name bootstrap. `--dombridge-callback-surface-test split-array-prototype` passes with snapshot load `init total=352ms`.
- 2026-05-27: YouTube player diagnostics around `g.zr("embed", class extends g.SU { ... })` show the registration function and Map methods are present; stubbing `g.zr` is entered but the TypeError counter remains, so the counter is not yet a reliable fatal-progress marker for this statement. Added Map-backed derived-class registration regressions and recorded the separate large-expression lowering stack-overflow finding.
- 2026-05-27: `dotnet build app/App.fsproj -v minimal` passes after adding the Map-backed derived-class registration regressions, with only the existing incomplete-pattern warnings in `SimTests.fs`.
- 2026-05-27: `--dombridge-callback-surface-test map-class-registration`, `mse-media-bridge`, and `mse-decode-frame` pass with snapshot loads around `init total=340-349ms`.
- 2026-05-27: Added YouTube module-loader cleanup regressions for rest arrays, spread-from-filter, `Array.prototype.forEach`, `Function.prototype.apply`, Promise scheduling, and method-receiver cleanup calls. `dotnet build app/App.fsproj -v minimal` passes with only existing `SimTests.fs` incomplete-pattern warnings, and `--dombridge-callback-surface-test youtube-module-cleanup` passes with snapshot load `init total=337ms`.
- 2026-05-27: Added comprehensive media bridge regressions for raw `ArrayBuffer` append transfer, offset typed-array append transfer, and append-before-attach decode/render. `dotnet build app/App.fsproj -v minimal` passes with only existing `SimTests.fs` incomplete-pattern warnings. `--dombridge-callback-surface-test mse-media-bridge-regression` passes all six media checks after a stale snapshot forced cold init (`init total=33927ms`) and rewrote the runtime/QuoteLang extension snapshot.
- 2026-05-27: Fixed baseline-v4 arrow `this` capture for Promise executors and nested arrows, including deferred body compilation. Focused `promise-arrow-this` callback-surface and reduced baseline-v4 regressions pass; YouTube progressed past ytembeds script #9 into player script #10.
- 2026-05-27: YouTube player script #10 then crashed through snapshotted `fn_apply` bad-call handling. LLDB mapped the caller to `fn_apply`; the bad target was a stale process-local diagnostic delegate immediate. Added `Function.apply` non-callable and snapshot external-target regressions, patched `fn_apply`'s callback into the snapshot external-target table, and validated a two-process temp snapshot create/load cycle returning `TypeError` with `JS_TRACE_FN_APPLY_BAD=1`.
- 2026-05-27: Replaced the default incomplete async/await OSR path with a baseline-v4 async Promise stub transform gated away from `JS_BASELINE_AWAIT_OSR_SCAFFOLD=1`. The focused async contract probe now returns `true:true`, and YouTube no longer aborts on the ytembeds async helper, but the page still renders black and stops before media traces.
- 2026-05-27: YouTube location diagnostic reached ytembeds ft1282 and identified the current TypeError around `b.o.location.href`, where `b` is `new class{constructor(a,b){this.j=a;this.o=b}}(window, window.document)`. This is now the next non-media browser/runtime blocker.
- 2026-05-27: An accidental broad `--test mse-media-bridge-regression` invocation ran the full test path instead of the named Chrome case and finished 224/241 with the existing Promise/dynamic import/MessageChannel/high-offset/accessor failures, so full-suite status remains open.
- 2026-05-27: Added media bridge regressions for early `play()` before MSE attach/open and two independent MSE video elements painted in separate regions. The first focused run exposed stale video session leakage across DOM contexts and a deferred-open guard that ignored sessions already moved to `Playing`.
- 2026-05-27: Fixed media bridge lifecycle by clearing video/MSE bridge state on new DOM contexts, preserving a hidden pending-play bit across MSE attachment, and allowing `VideoDecode.triggerDeferredOpen` to open any unopened non-error session, including one already marked `Playing`. `dotnet build app/App.fsproj -v minimal` passes, and `--dombridge-callback-surface-test mse-media-bridge-regression` passes all eight media checks with status 0.
- 2026-05-27: Added `window.top`/`window.parent` aliases plus focused global-surface coverage for the YouTube ytembeds `new class{...}(window, window.document)` location shape. `--dombridge-global-surface-test` passes and the previous ft1282 `location` TypeError disappears from the live YouTube probe.
- 2026-05-27: Added minimal `Intl.DateTimeFormat` and `Intl.NumberFormat` browser shims with global-surface coverage. `--dombridge-global-surface-test` passes and the ytembeds `DateTimeFormat` TypeError disappears from the live YouTube probe.
- 2026-05-27: Added dynamic-script fetch-error containment plus `--dombridge-dynamic-script-test` coverage for a missing external script. The focused regression passes; the live YouTube probe now logs the ytembeds dynamic module 404 as contained instead of aborting `writeEmbed()`.
- 2026-05-27: Latest YouTube probe after the dynamic-script containment has zero script #10/#11 TypeErrors and no `writeEmbed()` abort, but still has no app/player/video DOM and no media trace. Final state includes `ready=complete`, `app=0`, `pm=0`, `watch=0`, `video=0`, `bodyKids=8`, `ytcfg=object`, `ytInitialData=undefined`, and an idle YouTube scheduler with no queued jobs.
- 2026-05-27: Expanded the YouTube DOM probe to report body children, script status, and YouTube globals/config. The live probe shows `div#player` remains empty, the ytembeds/player scripts are loaded, `PLAYER_VARS` and embedded context config exist, `ytplayer` is undefined, and the dynamic ytembeds module script is marked errored.
- 2026-05-27: Tightened dynamic-script missing-resource behavior before returning to YouTube: fetch-failed dynamic scripts now dispatch `error`, expose `readyState=complete`, do not dispatch `load`, and still mark `data-error=true`. `dotnet build app/App.fsproj -v minimal` passes; `--dombridge-dynamic-script-test` passes the success, protocol-relative, and fetch-error cases.
- 2026-05-27: Diagnosed the remaining empty-player YouTube state to a malformed Closure module-loader URL for `r78Drb`: ytembeds expects `base-js.src` to be absolute so it can retain `k=` and `rs=` path segments. Added URL attribute reflection coverage for root-relative, page-relative, protocol-relative, and anchor URLs. `dotnet build app/App.fsproj -v minimal` passes; `--dombridge-dynamic-script-test` passes with the new URL reflection regression.
- 2026-05-27: After URL reflection, YouTube no longer fetches the malformed `r78Drb` URL, but still leaves `div#player` empty. Deep probe shows `yt.player.Application.create` exists, embedded context config is present, `base-js.src` is absolute, `writeEmbed` is undefined by final probe, and the reduced `missingFunc();` baseline-v4 run incorrectly returns `[object Object]` with status 0. Added a focused call-error browser/host regression and started fixing pending exception surfacing before returning to YouTube.

### 2026-05-27 - Module-ready same-script late-then regression

- Added `testModuleReadySameScriptLateThenSurfaceOnly` to cover the YouTube `_.Us` shape where module completion resolves readiness before a later same-script `.then` publishes the embed export.
- Validation passed: `dotnet build app/App.fsproj -v minimal` and `timeout 180s dotnet app/bin/Debug/net10.0/App.dll --dombridge-promise-late-then-test`.
- Result: the generic Promise/microtask checkpoint path handles same-script late `.then` before the next parser script. The live YouTube `writeEmbed` miss is likely either a YouTube-specific branch not resolving `_.Us`, a rejected readiness chain, or a callback/body issue inside the `_.Us.then` callback rather than the base late-then scheduler.

## 2026-05-27 - Media bridge lifecycle regression hardening

- Added regression coverage for removed SourceBuffers and stale MediaSources after video src replacement.
- Fixed media bridge lifecycle state so removed SourceBuffers and detached old MediaSources do not append bytes into the decoder host.
- Validation passed:
  - `dotnet build app/App.fsproj -v minimal`
  - `dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test mse-lifecycle-detach`
  - `dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test mse-media-bridge-regression`
- Snapshot note: first validation run rebuilt the stale snapshot; the second media regression loaded the rebuilt snapshot successfully in-process.

## 2026-05-27 - Closure URL parser regex blocker

- Fixed regexp bytecode retargeting for `ASSERT_START` inside atoms shifted by `?` quantifier insertion.
- Added Level 26 regression for YouTube/Closure module URL validation using the `Kb` URL parser shape.
- Residual regex correctness note: the full `Kb` path capture currently drops the leading slash after positive lookahead; the YouTube validation predicate still passes because `/_/js/` and `/k=` remain present. Keep this as a follow-up regex conformance bug, not the active YouTube blocker.

## 2026-05-27: Closure URL parser regression coverage

- Fixed grouped lookahead alternation codegen so alternation exits target `ASSERT_END` instead of skipping lookahead restoration.
- Added Level 26 regressions for non-consuming lookahead alternation and YouTube Closure URL parser path/module validation.
- Validation passed:
  - `dotnet build app/App.fsproj -v minimal`
  - `dotnet app/bin/Debug/net10.0/App.dll --baseline-v4-level 26`
  - `dotnet app/bin/Debug/net10.0/App.dll --dombridge-parser-script-test`


## 2026-05-27 - Object-spread clone preserves lexical `this` for Closure module URLs

- Added focused regressions for `{...this.j}` in ordinary functions/classes and a YouTube-shaped Closure `he.clone()` module URL builder.
- Added parser/DOM regression coverage for cloned base params producing `k/am/d/exm/ed/br/rs/m` module URLs instead of dropping to `/js/d=1/exm=...`.
- Fixed JsIR object-spread desugaring to use an arrow wrapper and taught arrow-this capture analysis that object-spread values can introduce a synthetic arrow using outer `this`.
- Focused validation passed: `dotnet build app/App.fsproj -v minimal`, `--baseline-run /tmp/object-spread-regression.js`, and `--dombridge-parser-script-test`.

## 2026-05-27 - Browser timer callbacks use global receiver

- Added DOM bridge timer regression coverage for `setTimeout`, `setInterval`, `requestAnimationFrame`, and `requestIdleCallback` callback receivers under strict callback code.
- Fixed the QuoteLang browser timer event loop to invoke timer-family callbacks with `globalThis` instead of `undefined`, matching browser callback receiver semantics.
- Validation passed: `dotnet build app/App.fsproj -v minimal` and `--dombridge-timer-test`.

## 2026-05-27 - Async diagnostics and class super spread burn-down

- Added regression coverage for async TypeError diagnostics fired from timer callbacks before returning to YouTube triage.
- Fixed derived-constructor `super(...arguments)` / tail-spread lowering to use `apply` instead of `call` with a spread expression.
- Fixed class method `super.method(name, ...tail)` lowering to use `Parent.prototype.method.apply(this, [name].concat(tail))` for tail spreads.
- Added focused Level 56 regressions for default derived constructor forwarding, constructor super spread initialization, and super-method tail spread forwarding.
- Validation: `--dombridge-timer-test` passes; baseline Level 56 passes `19/19`.


## 2026-05-27 - Super rewrite recursion gap

- Found YouTube player creation still failing after tail-spread `super` support because `super.Iq(...)` inside `try { for (...) ... } finally { ... }` was not rewritten by the class method rewriter.
- Added a Level 56 regression matching the YouTube event-emitter shape: super-method tail spread inside try/finally and a for loop.
- Expanded class `super` rewriting to recurse through loops, try/finally, switch, labels, with blocks, arrays/objects, spreads, comma/template/await/yield expressions, and arrow-function bodies.
- Validation: build passes; baseline Level 56 passes `20/20`.


## 2026-05-27 - Snapshot reload lazy callback refresh

- Found deferred class-method regression was snapshot-dependent: hot snapshot reload left `compiledCountNative` pointing at JIT code with the previous process's native counter address and skipped lazy callback initialization.
- Added deferred-body runtime regression for the YouTube-shaped class method: rest parameters, try/finally, for-loop, and `super.Iq(name, ...args.shift())`.
- Fixed runtime-extension snapshot restore to initialize lazy compilation process-local state after cloning the runtime image, republish `compiledCountNative`, and recapture the refreshed runtime image for later worlds.
- Validation: loaded-snapshot deferred class method passes; loaded-snapshot deferred YouTube-shaped super method passes `true:true:true`.


## 2026-05-27 - media bridge regression gate expanded

- Added `mse-youtube-like-bridge` to the DOM callback media regression suite.
- Coverage now includes old MediaSource attach, replacement with a live MediaSource, `sourceclose`, stale SourceBuffer append suppression, audio SourceBuffer exclusion from video decode, split live video appends, `endOfStream`, play/pause/play forwarding, decoder metadata/frame production, and painted frame pixels.
- Validation: `dotnet build app/App.fsproj -v minimal` passed; `JS_MANAGED_BOUNDARY_STRICT=1 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test mse-media-bridge-regression` passed.

## 2026-05-27 - media bridge control-surface regression

## 2026-05-27 - Await OSR call/box canonicalization

- Paused YouTube to address unresolved-await tier-up/OSR directly.
- Fixed B4-to-CPS mutable capture handoff by replacing unaligned env-slot pseudo-box pointers with aligned box-alias objects. CPS `loadbox/storebox` now follows aliases to the B4 env cell.
- Fixed suspended call lowering generically: `HLToCore` now binds call operands in source evaluation order when any call operand contains a suspension, so resume continuations keep the outer callee/receiver/args instead of accidentally using an inner awaited-call callee.
- Added regressions for nested async call result delivery through normal and optional calls, plus call-target side-effect ordering before await.
- Validation passed: `dotnet build app/App.fsproj --no-restore` and focused `--dombridge-callback-surface-test async-tier-up-complex`.
- Broad `--jsruntime-test` with await scaffold flags still fails existing strict-v4 Promise/event-dispatch surfaces; full-suite status remains open.

- Added `mse-control-surface` to lock the YouTube-probed MediaSource/SourceBuffer control shape before returning to live YouTube probes.
- Coverage includes writable `MediaSource.duration`, writable `SourceBuffer.timestampOffset`, `appendWindowStart`, `appendWindowEnd`, and `mode`, callable `abort()` and `remove()`, empty `TimeRanges` shape, open attached MediaSource state, and host bridge stats proving control calls do not forward decoder bytes.
- Included `mse-control-surface` in `mse-media-bridge-regression`.
- Validation passed: `dotnet build app/App.fsproj -v minimal`, `JS_MANAGED_BOUNDARY_STRICT=1 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test mse-control-surface`, and `JS_MANAGED_BOUNDARY_STRICT=1 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test mse-media-bridge-regression`.

## 2026-05-27 - Template literal coercion and fetch stream gate

- Cleared the YouTube `ft=4889` async bad-call by fixing template literal substitution lowering to coerce substitutions through string concatenation before member access.
- Added baseline regressions for adjacent numeric substitutions, single-substitution method receivers, and the YouTube `Object.entries` serializer shape.
- Live YouTube no longer reports the `g.EA`/`ft=4889` TypeError, but still creates `#movie_player` without `<video>`, `youtubei`, `googlevideo`, or MSE/media traffic.
- Next concrete browser-surface gap: player fetch gating checks `ReadableStream` and `Response.body.getReader()`, while the network runtime only exposed `text/json/arrayBuffer/blob/clone`.

## 2026-05-27 - ReadableStream and Response.body regression gate

- Added a focused DOM bridge regression for `ReadableStream`, `ReadableStreamDefaultReader`, constructed stream enqueue/close/read, reader cancel/release locking, `Response.body`, cloned response body isolation, and reader-driven `bodyUsed`.
- Implemented a minimal QuoteLang `ReadableStream` surface and attached fresh body streams to `Response` and `Response.clone()` results so YouTube's fetch-stream feature probe has a browser-shaped target.

## 2026-05-27 - YouTube media capability matrix gate

- Live YouTube with a real HTTP `Referer` now reaches `applicationInitialized`, but still does not create a `<video>` element or `youtubei`/`googlevideo`/MSE media traffic.
- Media bridge gap found before returning to YouTube: `MediaSource.isTypeSupported()` overclaimed every MIME string as supported and `canPlayType()` returned `maybe` for impossible media types. YouTube probes valid and invalid VP9/AV1/bitrate/dimension strings, so this can poison stream/path selection.
- Added `mse-youtube-capabilities` regression coverage for YouTube-shaped media capability probes, invalid codec rejection, HLS separation between media element and MSE support, media element TimeRanges, video playback quality, and WebKit playback target stubs.
- Tightened the QuoteLang media capability model to accept common AVC/AAC/VP8/VP9/AV1-low media strings and reject invalid profiles, impossible dimensions, excessive bitrates, and unknown codecs.
- Validation passed: `dotnet build app/App.fsproj -v minimal`, `JS_MANAGED_BOUNDARY_STRICT=1 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test mse-youtube-capabilities`, and `JS_MANAGED_BOUNDARY_STRICT=1 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test mse-media-bridge-regression`.

## 2026-05-27 - synthetic spread wrapper `this` capture fixed

- Fixed `JsAstToJsIR` arrow-this capture analysis for synthetic wrappers introduced by spread lowering.
- Covered spread method calls, index method calls, spread arguments, array spread, object spread/accessor wrappers, and arrow bodies under `with`/labels.
- Added Level 31 regressions for spread-call arguments and array spread preserving outer `this`.
- Validation: focused eager property/index/argument/array spread baseline runs passed; focused deferred property/index spread runs passed; Level 31 reports `18/20` with only the existing generator bailout tests failing.

## 2026-05-27 - Media bridge autoplay/playback regression gate

- Added a focused media bridge regression for YouTube-style startup checks before returning to live YouTube.
- Covered `navigator.getAutoplayPolicy`, `navigator.userActivation`, `HTMLMediaElement` network/ready constants, `playsInline`/`webkitPlaysInline`, inline media event handlers, `load()` metadata/canplay events, `play()`/`pause()` state transitions, and resolved play promises.
- Tightened SourceBuffer append event sequencing to expose `updatestart`, `update`, and `updateend` while keeping bridge byte forwarding covered by the existing MSE regression suite.
- Validation target before next YouTube run: `media-autoplay-bridge`, then `mse-media-bridge-regression`.

## 2026-05-27 - Media bridge shape regression fixed

- The expanded media bridge test initially exposed a real MSE attach regression: `video.src = URL.createObjectURL(mediaSource)` stopped reaching `HostDom.mediaMseAttach` after adding too many own media properties.
- Fixed by keeping only startup-critical media state as own properties and leaving `on*` event handler slots dynamic. Inline media handlers still work because assignment creates the handler property and dispatch looks up `on<type>` at event time.
- `HTMLMediaElement.readyState` is now a mutable media-owned numeric state, so `load()`/`play()` can report `HAVE_ENOUGH_DATA` without inheriting the generic element ready-state getter.
- Validation passed: `mse-blob-video` and full `mse-media-bridge-regression` under `JS_MANAGED_BOUNDARY_STRICT=1`; warm snapshot init was about 351ms.

## 2026-05-27 - Await OSR stack-slot canonicalization

- Await OSR now resolves CPS captures through JSIR eval-slot positions using a de-Bruijn-style left-to-right stack assignment. This removes another content/context-shaped repair path from the async resume descriptor path.
- Added focused regressions for ordered pre-await result-slot captures and local operand capture across suspension.

## 2026-05-28 media/fetch validation update

- Fixed large JS string lengths beyond 64k by moving string headers from a 16-bit length field to tag + 24-bit length and updating runtime, QuoteLang, BaselineV4, LowCodeGen string comparison, GC sizing, string property, and decode paths.
- Added a strict BaselineV4 large-string regression covering `.length`, `slice`, and `charCodeAt` past 64k.
- `fetch-lazy-body` now passes on the snapshot-loaded path: large `Response.text()` reports length 131102, streamed body reports length 131102, and consumed host body chains release after use.
- `fetch-arraybuffer-mse` passes, covering `Response.arrayBuffer()` feeding MediaSource without JS byte assembly.
- `mse-media-bridge-regression` passes, including SourceBuffer events, autoplay bridge, capability matrix, control surface, blob URL attach/sourceopen, video-byte decode host path, byte-form preservation, append-before-attach, decode-and-paint frame, fetch-arraybuffer-to-MSE, play-before-attach, multi-video isolation, removed/stale SourceBuffer handling, and YouTube-like live-stream selection.
- Snapshot load for immediate focused reruns is currently working, with observed init around 347-360ms after snapshot relocation.

Next active target: resume YouTube from navigation and alternate frame-progress validation with startup/snapshot latency checks until decoded/rendered YouTube frames are confirmed.
