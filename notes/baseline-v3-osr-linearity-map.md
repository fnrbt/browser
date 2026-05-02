# Baseline-v3 OSR via CPS/linearity metadata

This note records the corrected direction for async/await OSR. Do not grow the B3 OSR path by matching more JS source-tail micro-patterns.

## Goal

Use the existing await lowering in the HL/Core/CPS/linearity pipeline as the source of truth for resume semantics.

```text
B3 frame at await
  -> GC-safe heap snapshot
  -> map snapshot values into the real AwaitResume closure/env
  -> invoke lifted AwaitResume continuation
  -> existing Promise settlement observes result/rejection
```

## Why this is better

The pipeline already has the exact structures OSR needs:

- `Core.TAwait(expr, asyncPromise, resultVar, continuation)` keeps the exact post-await continuation term.
- `CpsEmit` lowers await to an `AwaitResume` continuation.
- `Linearity` turns that into `LLetAwait(var, promise, asyncPromise, resumeCont, resumeBody)` and computes/captures free variables for lifted continuations.
- `LowerToLowIR` already knows how to lift `AwaitResume` continuations into callable functions/closures and how to pass captured env values.

So OSR should map B3 snapshot values to that continuation's params/captures, not re-lower ad-hoc AST tails.

## Metadata now started

`Linearity.collectAwaitResumeInfos` collects first-cut metadata from a linearized program:

- enclosing function, when available
- await resume continuation name
- continuation params
- await result var
- async promise ident
- resume cont ident
- free vars of the continuation
- free vars of the post-await resume body
- whether the continuation has an env param

`Compile.dumpLinearityAwaitResumeMap` can dump this with:

```bash
JS_BASELINE_V3_OSR_DUMP_AWAIT_MAP=/tmp/osr-await-map.txt ...
```

or to stderr when `JS_BASELINE_V3_TRACE_OSR=1`.

## Current state

JS `EAwait` now lowers to `HL.Await` inside async functions, so the CPS/linearity path produces real `AwaitResume` continuations that the OSR metadata collector can see. This removes the old global-helper-name dependency from await lowering.

The real-AwaitResume OSR compile path is now the default await OSR path. It compiles the original async function through CPS/linearity, finds the lifted `AwaitResume` function, rewrites that continuation for OSR resume by replacing the inner `LLetAwait` with an explicit awaited-value parameter, builds a small wrapper that calls the continuation through the normal JIT closure-call path, and builds the continuation closure capture list from linearity metadata.

The previous AST-tail pattern scaffold has been removed from the active path. Existing regression labels still say "scaffold" in a few test names, but the implementation no longer uses source-tail usage-pattern matching.

Important correction: the OSR contract is not source-local based. It is frame-state based. A continuation may need source locals, compiler temporaries, eval-stack slots, control slots, constants, and nested continuation closures. See `notes/baseline-v3-osr-frame-state.md`. The current implementation has moved away from descriptor-order capture queues and toward canonical JSIR value points: each OSR-relevant value should have a `FrameSlotOrigin`, and each selected continuation capture should be numbered in closure order with one of those origins. Remaining label/alias recovery in capture planning is transitional scaffolding to be deleted as continuation capture origins become authoritative.

## Current blocker analysis

The real-AwaitResume path compiles and finds the lifted continuation, and snapshot capture mapping is correct in the simple case:

- async outer Promise capture maps to snapshot slot 10
- awaited Promise capture maps to snapshot slot 1
- local captures map to B3 locals array
- awaited Promise value is available as a concrete resume value

The fixed resume path is:

```text
B3 snapshot -> AwaitResume closure/env -> explicit awaited-value arg -> lifted continuation
```

Key details fixed:

1. Transformed Linearity verifies:
   - selected `AwaitResume` params are `[env; osrAwaited]`
   - the resumed copy no longer executes `LLetAwait`
   - post-await locals use the explicit resume value
2. LowIR for the selected lifted continuation verifies:
   - `Params = 2`
   - `EnvParam = true`
   - param 0 maps to env, param 1 maps to awaited value
3. The managed trampoline does not call the continuation directly anymore. Instead, OSR compiles a small wrapper function into the same filtered LowIR module. Managed code calls the wrapper through `fn_apply`, and the wrapper calls the real continuation with ordinary generated `LClosureCall`/`JsCallIndirect` code. This avoids duplicating the internal closure-call convention in managed assembly.
4. The OSR LowIR module is filtered to only the wrapper and selected lifted continuation. This avoids unrelated functions with duplicate local labels interfering with the continuation module.
5. Post-await throws are converted to the existing internal throw-completion marker array and rejected by the managed outer settlement path.
6. Throw-completion OSR through `finally` drops stale pre-suspension catch pops before lowering the selected resume continuation.
7. Direct-call helper functions compiled into the OSR module rewrite `load_global_this` to their `this` parameter, and OSR `this` reconstruction falls back to live globalThis for sloppy calls.
8. Boxed completion-state cells are represented as `FrameBox` / `OsrCaptureBox` and materialized once per box label so direct-call finally helpers and the selected continuation share mutations.
9. Any remaining raw `LThrow` in the OSR program is rewritten to the throw-marker array form to avoid entering the normal exception unwinder from a microtask continuation. Direct calls to helper functions that always halt with such a marker are rewritten to propagate that marker result, preserving `finally { throw ... }` overrides.

## Next steps

1. Give async functions a stable cross-pipeline identity:
   - B3 `ftIdx` / function source id
   - HL/Core function ident
   - CPS/linearity function ident

2. Carry origin metadata through generated/linearized vars:
   - JSIR canonical value point / `FrameSlotOrigin`
   - B3 local/param/capture/eval/control category
   - duplicate/generated var origin after linearity

3. Build an OSR descriptor keyed by `(ftIdx, osrPointId)`:
   - selected `AwaitResumeInfo`
   - numbered continuation captures in closure order
   - `capture[i] -> FrameSlotOrigin -> B3 snapshot location`
   - continuation function/closure construction recipe

4. Replace the current scaffold tail lowering in `compileBaselineV3OsrContinuation` with:
   - decode snapshot
   - construct env/closure for the selected `AwaitResume`
   - pass awaited value as its resume param
   - invoke the real lifted continuation

5. Only after the heap-closure path is correct, consider lower-level direct frame construction using LowIR/linearity frame maps.
