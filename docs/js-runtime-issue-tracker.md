# JS runtime issue tracker

Updated: 2026-05-28

## Active goals

- [ ] YouTube video frames from navigation at acceptable latency.
- [ ] Robust snapshot/base heap startup without fixed-address reload flakiness.
- [ ] Full JS runtime suite revalidated cleanly.
- [ ] DOM/media/browser regression pass after boundary-shape changes.

## Async await tier-up / OSR

- [x] Use canonical JSIR await-site assignment shared by baseline and CPS descriptors.
- [x] Remove expression-context matching from await OSR capture reconstruction.
- [x] Preserve full post-await tails so later awaits in the same async function still run.
- [x] Prevent later awaits in the same expression from polluting the selected await's eval slots.
- [x] Resume conditional/optional-call branches without treating branch control as eval-stack state.
- [x] Capture boxed mutable locals for await-resume closures and reload them at ordered use sites.
- [x] Add regressions for optional-call branch await and mutable local mutation while suspended.
- [x] Focused async tier-up regressions pass, including complex and labeled-control cases.

## Snapshot/startup/perf

- [ ] Full JS runtime suite still needs a clean run.
- [ ] Snapshot reload can fail with `MAP_FIXED_NOREPLACE failed at desired base`, causing repeated cold builtin compilation.
- [ ] Cold init probes remain too slow, roughly 18-20s in prior measurements.
- [ ] Base heap image construction and JIT-region relocation need robust load-anywhere behavior.

## Runtime source compilation / dynamic code

- [ ] Runtime-created JS snippets still need burn-down/audit.
- [ ] Generated inventory currently has zero managed heap/value/object/re-entry violations, but runtime JS source compilation hits remain.
- [ ] 104 primitive managed callback registrations remain to audit as legitimate host/page entrypoints or remove.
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
- [ ] Direct indexed reads/DataView over host-chain-backed buffers still need a zero-copy or lazy-materialized model if YouTube needs them.
- [ ] Host handle lifetime/refcount behavior needs comprehensive e2e coverage.
- [ ] DOM mutation and media paths need post-merge e2e coverage.
- [ ] WebAnimations hidden-slot state exists, but behavior model/timer hooks/style application/finished promises/YouTube patterns still need verification.

## Compatibility gaps

- [ ] WeakMap/WeakSet are compatibility-level hidden-slot arrays, not true ephemeron weak storage.
- [ ] Typed-array/bootstrap object shape still has temporary pieces.
- [ ] Structured clone is removed and needs a QuoteLang/JIT implementation over primitive/shared-buffer payloads if required.
