# JS runtime issue tracker

Updated: 2026-05-29

**Compiler checkpoint (`a14566b575`):** runtime 458/461 with the same three failures as the reference; both tiers matched all 891 reference conformance outcomes. Track the remaining compile-time gap in the [stack-safety ledger](COMPILER-STACK-SAFETY-PLAN.md#js-baseline-cost-after-removing-the-enlarged-compiler-stack).

## Active goals

- [ ] YouTube video frames from navigation at acceptable latency.
- [x] Robust snapshot/base heap startup without fixed-address reload flakiness in focused/full JS runtime validation.
- [x] Full JS runtime suite revalidated cleanly.
- [ ] DOM/media/browser regression pass after boundary-shape changes.

## Async await tier-up / OSR

- [x] Use canonical JSIR await-site assignment shared by baseline and CPS descriptors.
- [x] Remove expression-context matching from await OSR capture reconstruction.
- [x] Move await-ordinal and target-function descriptor walks into reusable JSIR traversal helpers instead of OSR-local expression-context pattern walks.
- [x] Slice nested sequence windows inside descriptor materialization and replace already-evaluated call arguments with canonical `FrameEval` placeholders so CPS descriptors do not recompile their source expressions.
- [x] Preserve full post-await tails so later awaits in the same async function still run.
- [x] Prevent later awaits in the same expression from polluting the selected await's eval slots.
- [x] Resume conditional/optional-call branches without treating branch control as eval-stack state.
- [x] Capture boxed mutable locals for await-resume closures and reload them at ordered use sites.
- [x] Add regressions for optional-call branch await, mutable local mutation while suspended, canonical descriptor slicing, and call-argument descriptor windows.
- [x] Focused async tier-up regressions pass, including lazy descriptor and scaffold suites.
- [x] Compact await-resume continuations to env? + reaction outcome args; pre-await values are captured by canonical frame origins instead of being preserved as formal continuation parameters.
- [x] Replace LowIR known array construction's per-element `arr_set` calls with direct in-bounds slot stores, fixing the wide `fn_apply` argument-array codegen explosion.
- [x] Many-argument await-resume descriptor no longer explodes in low/codegen. The synthetic 400-argument regression now guards continuation user params <= 2 and descriptor code size < 1MB.
- [x] Baseline awaits now check promise state before installing an await-resume continuation: fulfilled awaits continue in B4, rejected awaits throw through the normal path, and only pending awaits suspend/OSR.
- [x] Add regression proving `await Promise.resolve(...)` does not call `Promise.__setContinuationAny`; full JS runtime suite passed with this invariant.
- [ ] Descriptor materialization still happens earlier than the final design wants; remaining work is runtime materialization/snapshot at the pending-await boundary using canonical JSIR/frame slots shared by B4 and CPS.

## Snapshot/startup/perf

- [x] Baseline-V4 named-read IC now follows tag-7 forwarding headers (2026-05-29): arrays grown via `push` relocate and leave a forwarding header, so every named read (esp. `.length`) on them used to bail to the `obj_get_by_name` slow builtin. Measured grown-array `.length` 38,619ms→~325ms (~117x) for 5M reads; deltablue (octane) 361.9→235.0 ms/iter (35% faster); JS runtime suite 300/300. Only activates on tag-7, so non-forwarded reads are byte-identical. Profiling tooling added: `JS_PERFMAP=1` (perf symbol map for memfd JIT code), `JS_BUILTIN_COUNTERS=1` (builtin call counts + hot property names).
- [ ] Next B4 OO targets (measured, deltablue): `fn_apply` shared indirect call dispatch ~7%; `loose_eq` ~5%; array method reads (push/pop) inherently route through `obj_get_by_name`.
- [x] Full JS runtime suite revalidated with hot relocated snapshot on 2026-05-29: `296/296`.
- [x] Full JS runtime suite revalidated after compact await-resume ABI and direct array fill changes on 2026-05-29: `296/296`.
- [x] Full JS runtime suite revalidated after pending-only await continuation install on 2026-05-29: `300/300`.
- [ ] Cold compile profile on 2026-05-29: base runtime cold init still costs ~30s (`builtins` ~14.5-15.2s, `ic` ~10.6-11.1s, `prelude` ~4.8-5.1s). Hot snapshot init is now ~60-150ms in focused/full JS runtime runs.
- [x] Gate unconditional IC/object-set debug dumps and LetRec pipeline self-test behind explicit debug env vars.
- [x] Snapshot relocation regression passes; saved executable regions are reloaded at fresh bases and embedded JIT addresses are relocated.
- [x] Full JS runtime suite repeatedly loads `.cache/js-runtime-blv4.snap`, patches process-local external call targets, and avoids cold builtin compilation after snapshot refresh.
- [ ] Cold init probes remain too slow when the snapshot is stale/missing.
- [ ] Browser navigation still needs hot snapshot/base-image validation, not just JS runtime validation.

## Runtime source compilation / dynamic code

- [ ] Runtime-created JS snippets still need burn-down/audit.
- [ ] Generated inventory currently has zero managed heap/value/object/re-entry violations, but runtime JS source compilation hits remain.
- [ ] 104 primitive managed callback registrations remain to audit as legitimate host/page entrypoints or remove.
- [x] Publish inert `eval` binding through the dynamic compile builtin so YouTube no longer stops on `missingGlobalName=eval`.
- [ ] Dynamic `Function` is intentionally inert.
- [ ] Real dynamic import still needs host IPC / primitive-buffer module loading plumbing.

## Browser/media/DOM

- [ ] YouTube must be verified back to actual decoded/rendered video frames.
- [ ] Media bridge regression battery must stay green before YouTube attempts.
- [x] Add host-buffer-chain fetch decode regression for `Response.arrayBuffer()`, `Uint8Array` views, and `ReadableStream` chunks.
- [x] Add fetch-completion ordering regression so promise microtasks from completed network events run before due retry timers.
- [x] Add parser/lifecycle ordering regression so already-completed fetches resolve before load/retry callbacks consume manifest state.
- [x] Add timer-loop ordering regression so a fetch that completes during one timer is delivered before the next due retry timer.
- [x] Add timer-callback microtask ordering regression so long callback microtasks yield to ready fetch completions.
- [x] Add headless wait regression/API so near-future timers are visible before due time and browse settle does not exit early.
- [x] Add DOM/media regression for `insertBefore(node, null)` appending video nodes instead of dropping them.
- [x] Add DOM Range/Selection regression for YouTube's `Range` constructor constants, `document.createRange()`, contextual fragments, extraction, boundary checks, and selection APIs.
- [x] YouTube app bootstrap no longer dies on missing `Range`; `ytd-page-manager`, `ytd-watch-flexy`, and `ytd-app` custom elements register after the Range/Selection work.
- [x] Current YouTube dynamic script no longer stops on `missingGlobalName=eval`; inert eval lets the dynamic Google script compile/run far enough to expose later app/scheduler blockers.
- [x] Browser QuoteLang runtime extension snapshot persists DOM/WebRTC thunks; hot browser setup is about ~1.1s instead of recompiling browser runtime thunks.
- [ ] Current YouTube latency blocker is page execution, especially Kevlar `script#37` at ~48s and scheduler/timer callbacks that can run for tens of seconds.
- [ ] YouTube still not verified to actual decoded/rendered video frames; last probe had `video=1` but no confirmed MSE/source-buffer/media frame path.
- [ ] Direct indexed reads/DataView over host-chain-backed buffers still need a zero-copy or lazy-materialized model if YouTube needs them.
- [ ] Host handle lifetime/refcount behavior needs comprehensive e2e coverage.
- [ ] DOM mutation and media paths need post-merge e2e coverage.
- [ ] WebAnimations hidden-slot state exists, but behavior model/timer hooks/style application/finished promises/YouTube patterns still need verification.

## Compatibility gaps

- [ ] WeakMap/WeakSet are compatibility-level hidden-slot arrays, not true ephemeron weak storage.
- [ ] Typed-array/bootstrap object shape still has temporary pieces.
- [ ] Structured clone is removed and needs a QuoteLang/JIT implementation over primitive/shared-buffer payloads if required.
