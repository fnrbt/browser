# JS Runtime Tracker

Objective: recover YouTube decoded/rendered video frames from navigation at acceptable latency.

**Compiler cost (`a14566b575`):** stack-safe baseline compilation retained tiering and fetch behavior. Remaining issue: allocation and CPU overhead versus `0fabfea2`; [paired compile measurements](docs/COMPILER-STACK-SAFETY-PLAN.md#js-baseline-cost-after-removing-the-enlarged-compiler-stack). Page playback latency was not measured here.

## Active work

- Unresolved await tier-up/OSR: replace case explosion with canonical JSIR safepoints and structural frame origins.
- Async capability capture: no source-name matching. Promise, resolve, and reject are explicit frame-origin slots.
- Async capability origins must cross `FrameState.clear()` via preseeds before CPS conversion.
- Async syntax scaffold must preserve non-awaiting expression statements inside async bodies.
- Validation rhythm after await OSR is stable: alternate focused regression coverage, browser/YouTube progress probes, and perf probes based on highest current risk.

## Open issues

- Full JS runtime suite is not cleanly revalidated. Repeated runs hit fixed-address snapshot reload failures and fall back to cold runtime builtin compilation.
- Snapshot/startup remains too slow and flaky in-process. Cold init is around 18-20s in probes; snapshot load helps, but fixed-address JIT region conflicts cause slow fallback.
- QuoteLang tail-position statement compilation has broad blast radius. Focused spread regression is fixed, but all QuoteLang builtins need full JS/browser regression coverage.
- YouTube is not verified back to decoded/rendered video frames.
- WebAnimations is still incomplete as a browser model. Hidden-slot state exists, but behavior, frame/timer hooks, style application, finished promises, and YouTube patterns need verification.
- Runtime source compilation/source snippets are not fully eliminated. Inventory has zero managed heap/value/object/re-entry violations, but still reports runtime JS source compilation hits and 104 primitive managed callback registrations.
- Dynamic Function and real dynamic import are intentionally incomplete. Function returns an inert generated function; dynamic import wrapper resolves on the JIT side, but real module loading needs primitive-buffer/IPC plumbing.
- WeakMap/WeakSet are compatibility-level only. Hidden-slot backing arrays are not true ephemeron/weak storage.
- Typed-array/bootstrap shape still has stopgap pieces.
- Structured clone is removed rather than reimplemented. If required, rebuild it as a QuoteLang/JIT job over primitive/shared-buffer payloads.
- DOM/media/browser paths need clean regression coverage after the boundary merge. Host handle lifetime/refcount behavior and media/DOM mutation paths remain high risk.
- Media bridge needs comprehensive regression tests before returning to YouTube media debugging.
- OSR/tier-up has too many hand-coded cases. Consolidate equivalent contexts through canonical frame-state origins and shared suspend/resume descriptors.

## Current known good

- Managed-to-JIT re-entry inventory is zero.
- Raw JS value callback crossings inventory is zero.
- Managed JS value decoding inventory is zero.
- Managed JS object allocation inventory is zero.
- Managed heap/property/global access inventory is zero.
- Focused spread, Array.from, iterator stepping, hidden slots, and corrected Polymer fixture checks pass.

## OSR simplification plan

- Keep await/yield suspend points canonical at JSIR level, independent of where the await appears syntactically.
- Assign frame origins to logical values once and propagate them through SSA/CPS instead of matching generated names.
- Represent runtime capabilities such as async promise/resolve/reject as explicit origins, not source identifiers.
- Load resume captures from origins through one descriptor path, so nested awaits, branches, returns, and try/finally share the same mechanism.
- Add regressions for every newly exposed gap before using YouTube as the next probe.

## Validation notes

- `async-function-body` now passes with `JS_BASELINE_AWAIT_OSR_SCAFFOLD=1`, `JS_BASELINE_AWAIT_OSR_SYNTAX_SCAFFOLD=1`, and `JS_BASELINE_OSR_PROMISE_RESUME_SCAFFOLD=1`.
- `async-tier-up-complex` exposed a fixture bug rather than a runtime bug: `shape` expected `obj[await b]` to read `obj.k` while resolving `b` to `4`. The fixture now uses a separate unresolved promise for the string key and adds `numericShape` to regress numeric computed-key awaits separately.
- 2026-05-27 await-OSR update: focused `--dombridge-callback-surface-test async-tier-up-complex` passes after replacing mutable-capture env-slot pseudo pointers with aligned box-alias objects and after making `HLToCore` bind call operands in evaluation order whenever a call contains a suspension.
- Added regressions for nested async call result delivery through normal and optional calls, and for preserving pre-await call-target side effects across resume.
- Broad `--jsruntime-test` with await-OSR scaffold flags is still not clean. It now loads snapshots repeatedly instead of hitting `MAP_FIXED_NOREPLACE` in this run, but fails existing strict-v4 Promise/event-dispatch surfaces; the new promise-based await-OSR scaffold checks also report `undefined` in that mode, so full-suite status remains open.

- Await OSR default-on validation: `async-tier-up` passes without scaffold environment variables after making await OSR/syntax suspension lowering default-on. The env flags remain as opt-out switches with `0`, `false`, or `off`.
- OSR case explosion reduction: `compiler/IR/Linearity.fs` now uses a shared structural child mapper for await replacement, async resolve rewriting, and await discovery instead of duplicating per-node recursive case lists in each pass.

- Media bridge regression coverage: `mse-media-bridge-regression` passes. Covered SourceBuffer events, autoplay contract, YouTube capability matrix, blob attach, byte forwarding, ArrayBuffer/typed-array forms, delayed video attach, decoded frame painting, play-before-attach, multi-video isolation, removed/stale source buffers, and YouTube-like live-stream replacement.
- 2026-05-28 media bridge gate still passes under `JS_MANAGED_BOUNDARY_STRICT=1`; current live YouTube blocker is earlier than media/decode.
- 2026-05-28 live YouTube fetch trace exposed primitive network URL resolution failures: protocol-relative `//...` and root-relative `/youtubei/...` fetch/XHR messages reached `HttpClient` unresolved and failed as invalid request URIs. Fix is to resolve primitive fetch/XHR request URLs against the current page URL before host network dispatch, with focused `fetch-relative-urls` coverage.
- 2026-05-28 YouTube with a valid external embedder referrer moved past embed identity denial and exposed a parser desugaring bug: destructuring assignment was lowered through an IIFE ordinary function, losing method/constructor `this` for `[this.itag, this.X] = this.id.split(";")`. Fix direction: use an arrow IIFE for destructuring assignment sequencing and regress both generic method `this` and class-constructor `this`.

- Newly exposed await lowering gap: async syntax lowering of `continue` inside transformed `for` loops can skip the `for` step. The labeled-control regression uses explicit `while` increments to isolate labeled break/continue depth support; the `for`-continue step behavior still needs a dedicated fix/regression.

## OSR/tier-up simplification note

- Avoid syntax-context combinatorics for await OSR. The stable target is a canonical IR-level suspension form: baseline runs the outer function until a real await, then transfers to a single continuation shape whose captures are described by structural frame origins, not source names or syntactic pattern cases.
- Current mitigation: when the await syntax scaffold is active, baseline await resume descriptor generation is skipped. This prevents the unused descriptor compiler from rediscovering unsupported original-JSIR contexts such as labeled control flow and keeps one await ownership path active at a time.
- Remaining proper-OSR work: make the non-syntax path schedule fulfilled/rejected awaits asynchronously, wire rejected/fulfilled resume ABI explicitly, and lower arbitrary nested awaits to the same canonical continuation form before descriptor generation.

## 2026-05-27: YouTube JSIR lowering blockers

- Live YouTube embed script #9 exposed an optional-call parser desugaring bug: `cb?.(await value)` inside an async class method moved the `await` into a synthetic non-async function wrapper before JSIR lowering.
- Live YouTube embed/player scripts also exposed a `JsIRToHL` gap for `BinOp.Exp` when async descriptor generation walks a program containing `**`.
- Fix direction: preserve await in the current async context for the simple optional-call shape and lower JSIR exponentiation through the existing `math_pow` builtin.
- Follow-up blocker found by the optional-call regression: CPS frame metadata was still consumed by function cursor order, while B4 anonymous functions use structural `<b4-fn-id>` identities. Anonymous class-method awaits could shift descriptors so the outer await resumed with the wrong capture contract. Fixed by sharing canonical JSIR function identity between metadata scopes, JsIRToHL anonymous function names, and B4 await-site lookup.

## Validation update: async tier-up OSR/scaffold

- `async-labeled-control` passes with the descriptor-skip mitigation active under the await syntax scaffold.
- `async-tier-up` passes without explicit scaffold env flags, including async function body ordering, pending-await startup side effects, async return promise resolution, complex nested expression/loop/catch/finally cases, numeric computed-key regression, and labeled-control coverage.
- Warm snapshot behavior improved after runtime extension write: observed runtime init around 365ms with restored QuoteLang runtime extension thunks.

## Await OSR canonicalization work

- Added JSIR-level canonical await-site assignment. Await sites now have stable site ids, per-function ordinals, canonical pending/resume origins, eval stack origins, and control stack origins from a single JSIR walk.
- B4 OSR point registration now consumes the JSIR await-site table rather than separately cursoring anonymous safepoints. Await resume descriptors are keyed by canonical site id first and by canonical JSIR function identity second; the unsafe flat cursor fallback is removed.
- Baseline await syntax scaffold is no longer default-on. The default path is the proper B4-until-await path with CPS resume descriptors.
- B4 async await now always suspends through the promise/microtask continuation path when a canonical resume descriptor exists, including already-fulfilled awaits. This removes the synchronous fulfilled-await ordering bug from the proper OSR path.
- `promise_set_continuation_any` now schedules the continuation as a microtask for already-settled/non-promise values instead of only attaching to pending promises.
- Added `async-canonical-sites` regression to assert JSIR assigns ordered canonical await sites across call arguments, computed keys, object literals, and array literals without adding OSR context cases.

### Correction: await resume scheduling/capture handoff
- The attempted `promise_set_continuation_any` settled-promise scheduling change was reverted because it crossed QuoteLang runtime limits.
- Current design: B4 schedules non-pending await resume closures with `microtask_enqueue`; pending awaits still use `promise_set_continuation_any`.
- The await resume descriptor now carries the CPS/linearity awaited-promise origin so B4 can substitute the just-evaluated awaited value into the resume closure without matching synthetic names or expression-context shapes.

### 2026-05-27: Await OSR mutable boxes and call operand canonicalization
- Mutable captured locals crossing B4-to-CPS await resume now use `FrameBox(..., FrameLocal/FrameEnvSlot ...)` to allocate an aligned box-alias object pointing at the B4 env slot. CPS `loadbox/storebox` follows aliases, avoiding unaligned interior pseudo-pointers rejected by LowIR heap guards.
- `HLToCore.liftCF` now binds call callee/arguments in source evaluation order when any call operand contains a suspension. This avoids resuming a call with the inner awaited-call callee (`f.text`) where the outer callback (`cb`) belongs.
- Focused validation passed: `dotnet build app/App.fsproj --no-restore` and `timeout 300s env JS_BASELINE_TRACE_OSR=1 JS_BASELINE_AWAIT_OSR_DEBUG_ARGS=1 dotnet app/bin/Debug/net10.0/App.dll --dombridge-callback-surface-test async-tier-up-complex`.

## 2026-05-27 - Await OSR canonical stack-slot assignment

- Replaced Linearity's first-match origin repair with a canonical JSIR eval-slot resolver that consumes stack positions left-to-right. CPS resume descriptors now ask for `FrameEval n` positions instead of relying on generated temporary names or expression-context-specific cases.
- Added regressions for multiple pre-await result slots and pre-await local operand capture across an unresolved await.
- Next validation target: focused async tier-up/browser OSR suite, then broader runtime Promise/event-dispatch blockers before returning to YouTube frame probes.
