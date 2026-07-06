# Document-World Tracker

Date: 2026-06-14

This is the document-world current-state tracker. Completed step-by-step history belongs in git.

## Current State

- Offline CPS compilation, runtime artifact loading, selected-entry parser benchmarks, and the .NET parser yardstick are in place.
- Real HTML/CSS parser entries compile and run through CPS with stable checksums for the current fixtures.
- The shared-heap DOM vertical exists: JS-created DOM objects can flow into compiled F# layout and back out through JS-visible state.
- Renderer smoke coverage exists for document-world display lists and trace-backed HTML/CSS/script paths.
- Normal F# data is split from JS arrays and DOM hidden-slot objects. Shared DOM records are the explicit JS/F# ABI boundary.
- CPS optimization status lives in `CPS-OPTIMIZATION-TRACKER.md`; stage and representation rules live in `CPS-OPTIMIZATION-STAGES.md`.

## Guardrails

- Do not collapse normal F# arrays, lists, records, DUs, tuples, maps, or builders into JS arrays or DOM shared-object storage.
- Shared DOM objects, public JS API shape, registered builtins, exported callbacks, and shared globals are pinned contracts.
- Parser benchmarks and tiered-up JS CPS are open-world. Whole-program optimization is only for an explicitly marked private document-world slice.
- Use the real parser/layout sources as benchmarks, not benchmark-only parser rewrites.

## Active Queue

- Expand CPS record, DU, object, and member coverage required by the full layout/parser surface.
- Keep shrinking CPS/LowIR/codegen shape until parser output is no longer obviously bloated; then chase runtime against the .NET yardstick.
- Move parser/layout state wins into compiler optimizations for private F# data while keeping shared DOM/public objects on the JS/F# ABI.
- Add JS-callable F# exports and F#-callable JS callbacks for behavior, not direct field access.
- Fix or replace the body-level `pendingScript` queue path.
- Drain scripts and microtasks from the compiled F# document tick instead of from the harness.
- Run CPS-lowered real layout code through the real JS heap and builtin registry path.
- Hook compiled document-world layout/display-list output into the real browser app/window render loop.
