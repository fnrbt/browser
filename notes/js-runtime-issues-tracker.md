# JS runtime issues tracker

**Compiler cost:** the [stack-safety ledger](../docs/COMPILER-STACK-SAFETY-PLAN.md#js-baseline-cost-after-removing-the-enlarged-compiler-stack) tracks the remaining JS baseline allocation/CPU gap after `a14566b575`; the tiered real-fetch gate still passes.

## Active goal

Get YouTube back to decoded/rendered video frames from navigation with acceptable latency. Current priority is robust async/await tier-up and OSR at unresolved awaits, because it gates startup progress while slow compilation runs behind network/media waits.

## Open issues

- Full JS runtime suite still needs a clean revalidation. Previous `--jsruntime-test` attempts repeatedly hit snapshot reload failures from fixed-address JIT region conflicts and fell back to cold builtin compilation.
- Snapshot/startup remains too slow and flaky in-process. Cold init probes are still around 18-20s; snapshot load helps when it succeeds, but repeated runs still conflict with desired JIT regions.
- QuoteLang tail-position statement compilation fix has broad blast radius. The spread regression is fixed, but all QuoteLang builtins need full JS/browser regression coverage.
- YouTube is not yet verified back to actual video frames. Resume YouTube after async OSR is stable, alternating correctness and performance work.
- WebAnimations remains an incomplete browser model. Hidden-slot storage exists, but behavior, frame/timer hooks, style application, finished promises, and YouTube patterns still need verification.
- Runtime source compilation/source snippets are not fully eliminated. Generated inventory is clean for managed heap/value/object/re-entry violations, but runtime JS source compilation hits and primitive managed callback registrations still need audit and burn-down.
- `Function` and real dynamic `import()` are intentionally incomplete. Dynamic function construction is inert; real source/module loading still needs primitive-buffer/IPC plumbing.
- WeakMap/WeakSet are compatibility-level only. Backing arrays are hidden-slot based, not true ephemeron/weak storage.
- Typed-array/bootstrap shape still has stopgap pieces. Managed decoding/writing is gone, but bootstrap object shape remains temporary.
- Structured clone is removed rather than reimplemented. If required, restore it as a QuoteLang/JIT job over primitive/shared-buffer payloads.
- DOM/media/browser regressions still need a clean post-merge pass. Host handle lifetime/refcount behavior and media/DOM mutation paths need comprehensive e2e coverage.

## Current async OSR milestone

- Use canonical JSIR safepoints as the shared identity layer between baseline and CPS/Linearity.
- Treat eval/control locations as ordinal slots, de-Bruijn-style, instead of matching lowered names or enumerating expression context cases.
- Resume unresolved awaits through a generic await continuation. Pending promise reactions pass a settled outcome packet into the continuation; no-arg microtask resumes retain the existing captured-promise polling fallback.
- Regression coverage includes focused async pending, rejected catch/finally/outer rejection, complex nested expression/loop/catch/finally, labeled control, and static JSIR catch-control ordinal tests.

## Recent good state

- Managed-to-JIT re-entry, raw JS value callback crossings, managed JS value decoding, managed JS object allocation, managed heap/property/global access are at zero in the generated inventory.
- Spread, `Array.from`, iterator stepping, hidden slots, and the corrected Polymer fixture pass focused checks.
